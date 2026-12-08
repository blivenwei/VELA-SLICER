using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Support;

internal sealed record NormalRegionSlice(PolygonSet Slices, long ExternalWidthNm)
{
    /// <summary>去桥（<c>bridge_no_support</c>）数据；未开时为 null。</summary>
    public NormalBridgeCut? Bridges { get; init; }
}

/// <summary>
/// 去桥一个区域在本层的数据〔Lix SupportMaterial.cpp remove_bridges_from_contacts〕：<see cref="Perimeters"/> 为全部墙线（墙环从首点断开并回到首点、开放墙线原样），
/// <see cref="BottomBridge"/> 为底桥填充面，<see cref="HalfWidthNm"/> 为内墙桥接流 0.5·max(线宽, 线距) + 1 µm，<see cref="LowerGrowNm"/> 为外墙耗材喷嘴径的一半。
/// </summary>
internal sealed record NormalBridgeCut(IReadOnlyList<Point2[]> Perimeters, PolygonSet BottomBridge, float HalfWidthNm, float LowerGrowNm);

internal sealed record NormalLayerInput(PolygonSet Lslices, IReadOnlyList<NormalRegionSlice> Regions, long BottomNm, long TopNm)
{
    public long HeightNm => TopNm - BottomNm;

    /// <summary>本层有桥接挤出（悬垂墙或底桥填充）时各区域的平均桥接层高，否则 0。只在自由层高 + 厚桥时用。</summary>
    public long BridgingHeightNm { get; init; }
}

/// <summary>
/// 普通支撑顶部接触的参数。阈值角为配置原值（0 为重叠模式，按 <see cref="ThresholdOverlap"/>）。
/// <see cref="TopGapNm"/> 为 gap_support_object（同步时已按层高取整）；<see cref="SharpTailLineWidthNm"/> 为打界面耗材的头的 <c>line_width</c>
/// （尖尾传递与小悬垂聚类用）；格距、格角、线距为 grid 图样参数。
/// </summary>
internal sealed record NormalContactSettings(
    double ThresholdAngleDeg,
    int EnforceSupportLayers,
    bool BuildPlateOnly,
    long ExpansionNm,
    bool RemoveSmallOverhang,
    long SharpTailLineWidthNm,
    bool ZeroGapTop,
    bool Synced,
    long TopGapNm,
    long FirstLayerHeightNm,
    long SupportLayerHeightMinNm,
    long GridSpacingNm,
    double GridAngleDeg,
    long FlowSpacingNm)
{
    /// <summary>格位参照原点：物体坐标原点在任务坐标中的位置（实例锚点 P_I；见 <see cref="SupportGrid"/>）。</summary>
    public Point2 FrameOrigin { get; init; }

    /// <summary>自动支撑（<c>normal(auto)</c>）。<c>normal(manual)</c> 时为假：不按阈值角求自动悬垂、不检测与传递尖尾，支撑只来自增强体、<c>enforce_support_layers</c> 范围内的层与第 0 层。</summary>
    public bool Auto { get; init; } = true;

    /// <summary><c>support_style</c> = snug：提取只做闭运算与外平滑（<see cref="SupportGrid"/>），接触层不减稠密界面。</summary>
    public bool Snug { get; init; }

    /// <summary><c>thick_bridges</c>：自由层高下，有桥接挤出的层另出一个桥接接触层（<see cref="NormalLayerInput.BridgingHeightNm"/>）。</summary>
    public bool ThickBridges { get; init; }

    /// <summary><c>support_threshold_overlap</c>（阈值角 0 的重叠模式用）：值与是否百分数（百分数按外墙线宽 fw，否则 mm）。</summary>
    public double ThresholdOverlap { get; init; } = 50;

    /// <summary>见 <see cref="ThresholdOverlap"/>。</summary>
    public bool ThresholdOverlapPercent { get; init; } = true;

    /// <summary><c>bridge_no_support</c>：自动悬垂扣除两端有支承的直线悬垂墙段与底桥填充面（<see cref="NormalRegionSlice.Bridges"/>）。</summary>
    public bool BridgeNoSupport { get; init; }

    /// <summary>
    /// 本物体的筏（null 为无筏）。有筏时检测从物体第 0 层起：第 0 层的悬垂为整层 lslices，其接触层为筏接触层
    /// （层顶 <c>raft_contact_top_z</c>、层底 <c>raft_interface_top_z</c>）；N &gt; 1 时低于筏接触层的接触层抬到筏接触层。
    /// </summary>
    public Slicing.RaftPlan? Raft { get; init; }

    /// <summary><c>raft_expansion</c>（nm）：筏接触层的外扩。</summary>
    public long RaftExpansionNm { get; init; }

    /// <summary>只筏（有筏、不开支撑）：只算物体第 0 层的接触（原版 <c>num_layers = has_support() ? layer_count : 1</c>）。</summary>
    public bool RaftOnly { get; init; }

    /// <summary>有机树只筏：筏接触层直接取第 0 层 lslices ⊕ <c>raft_expansion</c>（斜接），不经支撑栅格提取〔Lix TreeSupport3D.cpp add_roof_unguarded〕。</summary>
    public bool OrganicRaft { get; init; }

    /// <summary>
    /// 由公用参数推导。同步 ⇔ <c>independent_support_layer_height</c> = 0 或开塔；同步时顶 Z 距取整为 round(g / h + ε)·h〔Lix Slicing.cpp，ε = 1e-4〕。
    /// 格距 = 基体间距 + 流线距（<see cref="CommonSupportParameters.BaseSpacingNm"/>），格角 = <c>support_angle</c>。
    /// </summary>
    internal static NormalContactSettings From(
        SupportParameterInputs i, CommonSupportParameters c, int enforceSupportLayers, long expansionNm, bool synced, long firstLayerHeightNm, long sharpTailLineWidthNm)
    {
        ArgumentNullException.ThrowIfNull(i);
        ArgumentNullException.ThrowIfNull(c);
        long h = i.LayerHeightNm;
        long gap = c.TopGapNm;
        if (synced && !c.TopZeroGap && h > 0)
        {
            gap = (long)Math.Floor(((double)gap / h) + 1e-4 + 0.5) * h;
        }

        return new NormalContactSettings(
            i.ThresholdAngleDeg, enforceSupportLayers, i.OnBuildPlateOnly, expansionNm, i.RemoveSmallOverhang, sharpTailLineWidthNm,
            c.TopZeroGap, synced, gap, firstLayerHeightNm, c.MinSupportLayerHeightNm, c.BaseSpacingNm, c.BaseAngleDeg, c.FlowSpacingNm)
        {
            Auto = i.SupportType.Trim() == "normal(auto)",
            Snug = c.Style == SupportStyle.Snug,
        };
    }
}

internal enum NormalLayerKind : byte
{
    TopContact = 0,
    BottomContact = 1,
    Base = 2,
}

/// <summary>一个普通支撑层（原版 <c>SupportGeneratorLayer</c>）。顶部接触在自由层高时 <see cref="HeightNm"/> 为 0（中间层分配时定）。<see cref="Polygons"/>
/// 为打印用；顶部接触另有向下投影用的 <see cref="ContactPolygons"/>、贴合的悬垂 <see cref="OverhangPolygons"/>、强制区 <see cref="EnforcerPolygons"/>。</summary>
internal sealed class NormalSupportLayer
{
    public NormalLayerKind Kind { get; init; } = NormalLayerKind.TopContact;

    public long PrintZNm { get; set; }

    public long BottomZNm { get; set; }

    public long HeightNm { get; set; }

    public int ObjectLayerAbove { get; init; } = -1;

    public int ObjectLayerBelow { get; init; } = -1;

    public long BottomPrintZNm => PrintZNm - HeightNm;

    // 自由层高的双精度影子值（mm；NaN 为未设，取 nm / 1e6）：原版接触层与中间层的 Z 按 double 求，相等附近的比较随浮点误差落向一边，
    // 本引擎按原版的取值与运算次序复算，用于自由层高的中间层分配。
    public double PrintZMm = double.NaN;
    public double BottomZMm = double.NaN;
    public double HeightMm = double.NaN;

    public double PrintZD => double.IsNaN(PrintZMm) ? PrintZNm / 1e6 : PrintZMm;

    public double BottomZD => double.IsNaN(BottomZMm) ? BottomZNm / 1e6 : BottomZMm;

    public double HeightD => double.IsNaN(HeightMm) ? HeightNm / 1e6 : HeightMm;

    /// <summary>按双精度值设 Z（nm 值取四舍五入，层厚 = 层顶 − 层底）。</summary>
    public void SetZ(double printZ, double bottomZ, double height)
    {
        PrintZMm = printZ;
        BottomZMm = bottomZ;
        HeightMm = height;
        PrintZNm = Mm(printZ);
        BottomZNm = Mm(bottomZ);
        HeightNm = Mm(height);
    }

    internal static long Mm(double mm) => (long)Math.Floor((mm * 1e6) + 0.5);

    public PolygonSet Polygons { get; set; } = PolygonSet.Empty;

    public PolygonSet ContactPolygons { get; set; } = PolygonSet.Empty;

    public PolygonSet OverhangPolygons { get; set; } = PolygonSet.Empty;

    public PolygonSet EnforcerPolygons { get; set; } = PolygonSet.Empty;
}

/// <summary>
/// 原版物体层 Z 的双精度值：<c>generate_object_layers</c> 逐层累加（print_z += 层厚），<c>Layer</c> 的层厚取 hi − lo、print_z 取 hi + zmin；
/// 支撑最小层高为各头最小层高与各物体层 max(0.01, 层厚) 之最小。
/// </summary>
internal static class LixLayerZ
{
    public static (double[] PrintZ, double[] Height) Of(IReadOnlyList<NormalLayerInput> layers)
    {
        int n = layers.Count;
        var pz = new double[n];
        var h = new double[n];
        if (n == 0)
        {
            return (pz, h);
        }

        double zmin = layers[0].BottomNm / 1e6;
        double lo = 0;
        double hi = (layers[0].TopNm - layers[0].BottomNm) / 1e6;
        pz[0] = hi + zmin;
        h[0] = hi - lo;
        for (int k = 1; k < n; k++)
        {
            lo = hi;
            hi = lo + ((layers[k].TopNm - layers[k].BottomNm) / 1e6);
            pz[k] = hi + zmin;
            h[k] = hi - lo;
        }

        return (pz, h);
    }

    public static double MinHeight(long minNm, double[] heights)
    {
        double m = minNm / 1e6;
        foreach (double x in heights)
        {
            m = Math.Min(m, Math.Max(0.01, x));
        }

        return m;
    }
}

/// <summary>
/// 普通支撑的悬垂检测与顶部接触层。按原版行为自写，不逐行移植〔Lix SupportMaterial.cpp：buildplate_covered、detect_overhangs、detect_contacts、
/// sync_gap_with_object_layer、new_contact_layer、fill_contact_layer、merge_contact_layers、top_contact_layers〕。
/// <para>
/// 确定性：逐层并行段（悬垂、接触）各写本层槽位；尖尾传递、小悬垂聚类、合并串行按层序。合并前按 print_z 稳定排序（原版 <c>std::sort</c>，同 Z 时次序未定）。
/// 实现 auto 与 manual、无筏与去桥（<c>bridge_no_support</c>）。自由层高 + 厚桥时有桥接挤出的层另出第二接触层。
/// </para>
/// </summary>
/// <summary>顶部接触的结果：接触层（按 print_z 升序，已合并）、每层尖尾（按裁剪口径求并）、落床掩膜（未开只落床时各层为空）。</summary>
internal sealed record NormalContactResult(List<NormalSupportLayer> Contacts, PolygonSet[] SharpTails, PolygonSet[] BuildPlateCovered)
{
    /// <summary>接触层低于首层而丢弃的悬垂区（按悬垂所在物体层号；没有为空集），供调用方告警。</summary>
    public PolygonSet[] DroppedBelowFirstLayer { get; init; } = [];
}

internal static class NormalContacts
{
    private const long EpsilonNm = TreeGeometry.EpsilonNm;
    private const long WellSupportedNm = 6_000_000;               // 6 mm
    private const double WellSupportedArea = 6e6 * 6e6;           // 36 mm²
    private const long SharpTailMaxHeightNm = 16_000_000;         // 16 mm
    private const long CantileverNm = 3_000_000;                  // 3 mm
    private const long BlockerGrowNm = 1000 * EpsilonNm;          // 1000 · SCALED_EPSILON = 0.1 mm
    private const long BuildPlateGrowNm = 10_000;                 // 0.01 mm
    private const double DefaultMiter = 3;

    internal static NormalContactResult Detect(
        IReadOnlyList<NormalLayerInput> layers, IReadOnlyList<PolygonSet> enforcers, IReadOnlyList<PolygonSet> blockers, NormalContactSettings s, ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(enforcers);
        ArgumentNullException.ThrowIfNull(blockers);
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(parallel);
        return new Run(layers, enforcers, blockers, s, parallel).Contacts();
    }

    private sealed class Run
    {
        private readonly IReadOnlyList<NormalLayerInput> _layers;
        private readonly NormalContactSettings _s;
        private readonly ParallelOptions _parallel;
        private readonly CancellationToken _ct;
        private readonly GeoWorkspacePool _pool = new();
        private readonly PolygonSet[] _blockers;
        private readonly PolygonSet[] _enforcers;
        private readonly PolygonSet[] _covered;
        private readonly List<Polygon>[] _overhangs;
        private readonly double[] _zPrint;
        private readonly double[] _zHeight;
        private readonly double _minD;

        // 本层有悬垂被小悬垂去除清空（原版 overhang->clear() 留下空多边形，overhang_polygons 仍非空，照样出一个空接触层）。
        private readonly bool[] _clearedOverhang;
        private readonly List<(Polygon Area, long Height)>[] _tails;
        private readonly PolygonSet[] _cantilevers;
        private readonly PolygonSet[] _dropped;
        private readonly int _n;

        // 检测的层范围 [_start, _count)：有筏时从第 0 层起，只筏时只有第 0 层。
        private readonly int _start;
        private readonly int _count;

        public Run(IReadOnlyList<NormalLayerInput> layers, IReadOnlyList<PolygonSet> enforcers, IReadOnlyList<PolygonSet> blockers, NormalContactSettings s, ParallelOptions parallel)
        {
            _layers = layers;
            _s = s;
            _parallel = parallel;
            _ct = parallel.CancellationToken;
            _n = layers.Count;
            _start = s.Raft is null ? 1 : 0;
            _count = s.RaftOnly ? Math.Min(1, _n) : _n;
            _overhangs = new List<Polygon>[_n];
            _clearedOverhang = new bool[_n];
            (_zPrint, _zHeight) = LixLayerZ.Of(layers);
            _minD = LixLayerZ.MinHeight(s.SupportLayerHeightMinNm, _zHeight);
            _tails = new List<(Polygon, long)>[_n];
            _cantilevers = new PolygonSet[_n];
            _dropped = new PolygonSet[_n];
            Array.Fill(_dropped, PolygonSet.Empty);
            _blockers = new PolygonSet[_n];
            _enforcers = new PolygonSet[_n];
            for (int i = 0; i < _n; i++)
            {
                _overhangs[i] = [];
                _tails[i] = [];
                _cantilevers[i] = PolygonSet.Empty;

                // 阻断体先求并再外扩 0.1 mm（防止阻断条带只盖住两层间投影留下窄残余）。
                PolygonSet b = i < blockers.Count ? blockers[i] : PolygonSet.Empty;
                _blockers[i] = b.Count == 0 ? b : Geo(g => g.Offset(g.Union([b]), BlockerGrowNm, JoinKind.Miter, DefaultMiter));
                _enforcers[i] = i < enforcers.Count ? enforcers[i] : PolygonSet.Empty;
            }

            _covered = BuildPlateCovered();
        }

        public NormalContactResult Contacts()
        {
            // 无筏时检测从第 1 层起，有筏时从第 0 层起（SM 2128）。
            ForLayers(_start, k => Overhangs(k));
            if (_s.Auto)
            {
                PropagateSharpTails();
            }

            if (_s.RemoveSmallOverhang)
            {
                RemoveSmallOverhangs();
            }

            var slots = new NormalSupportLayer?[2 * _n];
            ForLayers(_start, k => (slots[2 * k], slots[(2 * k) + 1]) = ContactLayer(k));
            var result = new List<NormalSupportLayer>();
            foreach (NormalSupportLayer? c in slots)
            {
                if (c is not null)
                {
                    result.Add(c);
                }
            }

            var tails = new PolygonSet[_n];
            for (int k = 0; k < _n; k++)
            {
                var lt = new List<Polygon>(_tails[k].Count);
                foreach ((Polygon a, _) in _tails[k])
                {
                    lt.Add(a);
                }

                tails[k] = lt.Count == 0 ? PolygonSet.Empty : Geo(g => g.UnionRings(Rings(lt)));
            }

            return new NormalContactResult(Merge(result), tails, _covered) { DroppedBelowFirstLayer = _dropped };
        }

        // ---- 落床掩膜：层 k = 第 0…k−1 层 lslices 各 ⊕ 0.01 mm 之并（逐层累积）----
        private PolygonSet[] BuildPlateCovered()
        {
            var covered = new PolygonSet[_n];
            Array.Fill(covered, PolygonSet.Empty);
            if (!_s.BuildPlateOnly)
            {
                return covered;
            }

            for (int k = 1; k < _n; k++)
            {
                _ct.ThrowIfCancellationRequested();
                PolygonSet prev = covered[k - 1];
                PolygonSet lower = _layers[k - 1].Lslices;
                covered[k] = Geo(g => g.Union([prev, g.Offset(lower, BuildPlateGrowNm, JoinKind.Miter, DefaultMiter)]));
            }

            return covered;
        }

        // ---- 悬垂（SM 1370 detect_overhangs，auto，k ≥ 1）----
        private void Overhangs(int k)
        {
            NormalLayerInput layer = _layers[k];
            if (k == 0)
            {
                RaftOverhangs(layer);
                return;
            }

            if (layer.Regions.Count == 0)
            {
                return;
            }

            NormalLayerInput lower = _layers[k - 1];
            double rad = Math.Min(_s.ThresholdAngleDeg > 0 ? _s.ThresholdAngleDeg + 1 : 0, 89) * Math.PI / 180; // 0 为重叠模式
            long frontFw = layer.Regions[0].ExternalWidthNm;
            long lowerOffset = 0;
            var overhangParts = new List<PolygonSet>();
            List<(Polygon Area, long Height)> tails = _tails[k];
            PolygonSet blocker = _blockers[k];
            GeoWorkspace ws = _pool.Rent();
            try
            {
                var g = new SupportGeo(ws, _ct);

                // 下层岛中 ⊖ fw/2 后不空的（fw 取第一个区域；细到挤不出的下层岛不算支撑，SM 1427）。
                var filtered = new List<Polygon>();
                for (int i = 0; i < lower.Lslices.Count; i++)
                {
                    PolygonSet one = Single(lower.Lslices[i]);
                    if (g.Offset(one, -frontFw / 2, JoinKind.Miter, DefaultMiter).Count > 0)
                    {
                        filtered.Add(lower.Lslices[i]);
                    }
                }

                PolygonSet lowerFiltered = filtered.Count == lower.Lslices.Count ? lower.Lslices : PolygonSet.Create(filtered);
                PolygonSet lowerPolys = lower.Lslices;
                PolygonSet covered = _covered[k];
                foreach (NormalRegionSlice region in layer.Regions)
                {
                    long fw = region.ExternalWidthNm;
                    // 阈值角 > 0：o = h / tan；= 0（重叠模式）：o = fw − 重叠阈值（百分数按 fw）。
                    lowerOffset = k < _s.EnforceSupportLayers ? 0
                        : rad > 0 ? RoundNm(lower.HeightNm / Math.Tan(rad))
                        : RoundNm(fw - (_s.ThresholdOverlapPercent ? fw * _s.ThresholdOverlap / 100 : _s.ThresholdOverlap * 1e6));
                    PolygonSet diff;
                    if (lowerOffset == 0)
                    {
                        diff = g.Difference(region.Slices, lowerPolys);
                        if (_s.BuildPlateOnly)
                        {
                            diff = g.Difference(diff, covered);
                        }
                    }
                    else if (!_s.Auto)
                    {
                        // manual：本层本区域没有自动悬垂（增强体另行并入）。
                        diff = PolygonSet.Empty;
                    }
                    else
                    {
                        diff = g.Difference(region.Slices, g.Offset(lowerPolys, lowerOffset, JoinKind.Square, DefaultMiter));
                        if (_s.BuildPlateOnly && covered.Count > 0)
                        {
                            diff = g.Difference(diff, covered);
                        }

                        // 按偏移外扩回去、交区域、减下层，使下方柱子更宽（SM 1484）。
                        if (diff.Count > 0)
                        {
                            diff = g.Difference(g.Intersect(g.Offset(diff, lowerOffset, JoinKind.Square, DefaultMiter), region.Slices), lowerPolys);
                        }

                        // 尖尾：下方 ⊕ fw/2 内没有可挤出的下层岛、面积 < 36 mm²、⊖ 0.1·fw 不空。
                        var tailParts = new List<PolygonSet> { diff };
                        for (int i = 0; i < region.Slices.Count; i++)
                        {
                            PolygonSet expoly = Single(region.Slices[i]);
                            if (g.Offset(expoly, -fw / 2, JoinKind.Miter, DefaultMiter).Count == 0)
                            {
                                continue;
                            }

                            if (Overlaps(g, g.Offset(expoly, fw / 2, JoinKind.Miter, DefaultMiter), lowerFiltered))
                            {
                                continue;
                            }

                            if (!(TreeGeometry.Area(expoly) < WellSupportedArea) || g.Offset(expoly, -RoundNm(0.1 * fw), JoinKind.Miter, DefaultMiter).Count == 0)
                            {
                                continue;
                            }

                            tails.Add((region.Slices[i], layer.HeightNm));
                            tailParts.Add(g.Offset(g.Difference(expoly, lowerFiltered), RoundNm(0.05 * fw), JoinKind.Miter, DefaultMiter));
                        }

                        diff = tailParts.Count == 1 ? diff : g.Union(tailParts);
                    }

                    if (diff.Count == 0)
                    {
                        continue;
                    }

                    // 阻断（同时裁本层已记的尖尾，SM 1505）。
                    if (blocker.Count > 0)
                    {
                        diff = g.Difference(diff, blocker);
                        TrimTails(g, tails, blocker);
                    }

                    if (_s.BridgeNoSupport && region.Bridges is { } cut)
                    {
                        diff = RemoveBridges(diff, cut, lower.Lslices, fw);
                    }

                    if (diff.Count == 0 || g.Offset(diff, -RoundNm(0.1 * fw), JoinKind.Miter, DefaultMiter).Count == 0)
                    {
                        continue;
                    }

                    if (_s.ExpansionNm != 0)
                    {
                        diff = g.Offset(diff, _s.ExpansionNm, JoinKind.Square, DefaultMiter);
                    }

                    overhangParts.Add(diff);
                }

                PolygonSet areas = g.Union(overhangParts);
                for (int i = 0; i < areas.Count; i++)
                {
                    _overhangs[k].Add(areas[i]);
                }

                _cantilevers[k] = Cantilevers(g, areas, lower.Lslices, Math.Max(frontFw, lowerOffset));
            }
            finally
            {
                _pool.Return(ws);
            }
        }

        // 有筏的第 0 层：悬垂为整层 lslices（不填孔）；包围盒不是两边都 > 6 mm 的岛记为尖尾（层高为本层层厚）。不按阻断体裁。
        private void RaftOverhangs(NormalLayerInput layer)
        {
            PolygonSet areas = Geo(g => g.Union([layer.Lslices]));
            for (int i = 0; i < layer.Lslices.Count; i++)
            {
                (long w, long h) = Size(TreeGeometry.Box(Single(layer.Lslices[i])));
                if (!(w > WellSupportedNm && h > WellSupportedNm))
                {
                    _tails[0].Add((layer.Lslices[i], layer.HeightNm));
                }
            }

            for (int i = 0; i < areas.Count; i++)
            {
                _overhangs[0].Add(areas[i]);
            }
        }

        // 去桥〔Lix SupportMaterial.cpp〕：墙线减去下层 ⊕ 喷嘴径/2（方角）得悬垂墙段；直线段两端各延长 fw，两端都落在下层岛内的加厚为 HalfWidth 的条（方角、平头），
        // 求并后并入底桥填充面，再从接触区扣除（安全偏置）。原版 unsupported_bridge_edges 恒空，那一项不做。全程走 Clipper1 兼容通道。
        private static PolygonSet RemoveBridges(PolygonSet contact, NormalBridgeCut cut, PolygonSet lowerSlices, long fw)
        {
            List<List<C1.IntPoint>> bridges = BridgeRemoval.PerimeterStrips(cut.Perimeters, lowerSlices, cut.LowerGrowNm, fw, cut.HalfWidthNm, double.PositiveInfinity);
            bridges.AddRange(Clipper1Ops.ToPaths(cut.BottomBridge));
            if (bridges.Count == 0)
            {
                return contact;
            }

            bridges = Clipper1Ops.Union(bridges);
            return Clipper1Ops.FromPaths(Clipper1Ops.Boolean(C1.ClipType.ctDifference, Clipper1Ops.ToPaths(contact), bridges, safety: true));
        }

        // 尖尾被阻断裁去（原版 diff_ex 后的岛替换原列表，高度按原序号对应；裁后岛数变化时原版按位置错配，这里每块沿用其来源的高度）。
        private static void TrimTails(SupportGeo g, List<(Polygon Area, long Height)> tails, PolygonSet blocker)
        {
            var kept = new List<(Polygon, long)>();
            foreach ((Polygon a, long h) in tails)
            {
                PolygonSet rest = g.Difference(Single(a), blocker);
                for (int i = 0; i < rest.Count; i++)
                {
                    kept.Add((rest[i], h));
                }
            }

            tails.Clear();
            tails.AddRange(kept);
        }

        // 悬臂：悬垂 ∩ (下层 ⊕ (max(fw, 偏移) + 0.1 mm)) 为有支撑边界；外轮廓顶点到边界环顶点的最近距离之最大值 > 3 mm。
        private static PolygonSet Cantilevers(SupportGeo g, PolygonSet areas, PolygonSet lower, long grow)
        {
            if (areas.Count == 0)
            {
                return PolygonSet.Empty;
            }

            PolygonSet lowerGrown = g.Offset(lower, grow + 100_000, JoinKind.Miter, DefaultMiter);
            var result = new List<Polygon>();
            for (int i = 0; i < areas.Count; i++)
            {
                PolygonSet boundary = g.Intersect(Single(areas[i]), lowerGrown);
                if (boundary.Count == 0)
                {
                    continue;
                }

                double max = 0;
                foreach (Point2 p in areas[i].Outer)
                {
                    double best = double.MaxValue;
                    for (int b = 0; b < boundary.Count; b++)
                    {
                        foreach (Point2[] ring in boundary[b].Rings())
                        {
                            foreach (Point2 q in ring)
                            {
                                double dx = q.X - p.X, dy = q.Y - p.Y;
                                best = Math.Min(best, Math.Sqrt((dx * dx) + (dy * dy)));
                            }
                        }
                    }

                    max = Math.Max(max, best);
                }

                if (max > CantileverNm)
                {
                    result.Add(areas[i]);
                }
            }

            return PolygonSet.Create(result);
        }

        // ---- 尖尾向上传递（SM 2158，串行，auto）----
        private void PropagateSharpTails()
        {
            long ew = _s.SharpTailLineWidthNm;
            for (int k = 1; k < _count; k++)
            {
                _ct.ThrowIfCancellationRequested();
                List<(Polygon Area, long Height)> lowerTails = _tails[k - 1];
                if (lowerTails.Count == 0)
                {
                    continue;
                }

                NormalLayerInput layer = _layers[k];
                GeoWorkspace ws = _pool.Rent();
                try
                {
                    var g = new SupportGeo(ws, _ct);
                    var lt = new List<Polygon>(lowerTails.Count);
                    foreach ((Polygon a, _) in lowerTails)
                    {
                        lt.Add(a);
                    }

                    PolygonSet lowerSet = g.UnionRings(Rings(lt));
                    BoundingBox2 lowerBox = TreeGeometry.Box(lowerSet);
                    for (int i = 0; i < layer.Lslices.Count; i++)
                    {
                        PolygonSet expoly = Single(layer.Lslices[i]);
                        PolygonSet supported = g.Intersect(expoly, lowerSet);
                        if (supported.Count == 0)
                        {
                            continue;
                        }

                        (long sx, long sy) = Size(TreeGeometry.Box(supported));
                        if (sx > WellSupportedNm && sy > WellSupportedNm)
                        {
                            continue;
                        }

                        long accum = layer.HeightNm;
                        foreach ((Polygon a, long h) in lowerTails)
                        {
                            if (Overlaps(g, Single(a), expoly))
                            {
                                accum += h;
                                break;
                            }
                        }

                        if (accum > SharpTailMaxHeightNm)
                        {
                            continue;
                        }

                        PolygonSet grown = g.Difference(expoly, lowerSet);
                        (long gx, long gy) = Size(TreeGeometry.Box(grown));
                        (long lx, long ly) = Size(lowerBox);
                        if ((gx - lx > 5_000_000 && gy - ly > 5_000_000) || g.Offset(grown, -5 * ew, JoinKind.Miter, DefaultMiter).Count > 0)
                        {
                            continue;
                        }

                        _tails[k].Add((layer.Lslices[i], accum));
                        PolygonSet overhang = g.Difference(expoly, _layers[k - 1].Lslices);
                        if (_blockers[k].Count > 0)
                        {
                            overhang = g.Difference(overhang, _blockers[k]);
                        }

                        for (int j = 0; j < overhang.Count; j++)
                        {
                            _overhangs[k].Add(overhang[j]);
                        }
                    }
                }
                finally
                {
                    _pool.Return(ws);
                }
            }
        }

        // ---- 小悬垂去除（SM 2247，support_remove_small_overhang）----
        private sealed class Cluster
        {
            public readonly List<(int Layer, int Index)> Members = [];
            public PolygonSet Dilated = PolygonSet.Empty;
            public int MinLayer = int.MaxValue;
            public int MaxLayer = int.MinValue;
            public bool Cantilever;
        }

        private void RemoveSmallOverhangs()
        {
            long fw = _s.SharpTailLineWidthNm;
            var clusters = new List<Cluster>();
            GeoWorkspace ws = _pool.Rent();
            try
            {
                var g = new SupportGeo(ws, _ct);
                for (int k = _start; k < _count; k++)
                {
                    _ct.ThrowIfCancellationRequested();
                    for (int i = 0; i < _overhangs[k].Count; i++)
                    {
                        PolygonSet one = Single(_overhangs[k][i]);
                        PolygonSet dilated = g.Offset(one, fw, JoinKind.Miter, DefaultMiter);
                        Cluster? c = null;
                        foreach (Cluster ci in clusters)
                        {
                            if (k >= ci.MinLayer - 1 && k <= ci.MaxLayer + 1 && Overlaps(g, dilated, ci.Dilated))
                            {
                                c = ci;
                                break;
                            }
                        }

                        if (c is null)
                        {
                            c = new Cluster();
                            clusters.Add(c);
                        }

                        c.Members.Add((k, i));
                        if (dilated.Count > 0)
                        {
                            c.Dilated = g.Union([c.Dilated, dilated]);
                        }

                        c.MinLayer = Math.Min(c.MinLayer, k);
                        c.MaxLayer = Math.Max(c.MaxLayer, k);
                        if (Overlaps(g, one, _cantilevers[k]))
                        {
                            c.Cantilever = true;
                        }
                    }
                }

                var removed = new HashSet<(int, int)>();
                foreach (Cluster c in clusters)
                {
                    bool tail = false;
                    for (int k = c.MinLayer; k <= c.MaxLayer && !tail; k++)
                    {
                        var lt = new List<Polygon>(_tails[k].Count);
                        foreach ((Polygon a, _) in _tails[k])
                        {
                            lt.Add(a);
                        }

                        tail = lt.Count > 0 && Overlaps(g, g.UnionRings(Rings(lt)), c.Dilated);
                    }

                    if (tail || c.Cantilever)
                    {
                        continue;
                    }

                    (long sx, long sy) = Size(TreeGeometry.Box(g.Offset(c.Dilated, -fw, JoinKind.Miter, DefaultMiter)));
                    if (sx < 2 * fw || sy < 2 * fw)
                    {
                        foreach ((int, int) m in c.Members)
                        {
                            removed.Add(m);
                        }
                    }
                }

                for (int k = _start; k < _count; k++)
                {
                    List<Polygon> list = _overhangs[k];
                    var kept = new List<Polygon>(list.Count);
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (!removed.Contains((k, i)))
                        {
                            kept.Add(list[i]);
                        }
                    }

                    _clearedOverhang[k] = kept.Count < list.Count;
                    _overhangs[k] = kept;
                }
            }
            finally
            {
                _pool.Return(ws);
            }
        }

        // ---- 接触区、接触层 Z、接触层多边形（SM 1551、1723、1827）----
        private (NormalSupportLayer? Contact, NormalSupportLayer? Bridging) ContactLayer(int k)
        {
            NormalLayerInput layer = _layers[k];
            if (k == 0)
            {
                return (RaftContact(), null);
            }

            if (layer.Regions.Count == 0)
            {
                return (null, null);
            }

            GeoWorkspace ws = _pool.Rent();
            try
            {
                var g = new SupportGeo(ws, _ct);
                PolygonSet overhang = g.UnionRings(Rings(_overhangs[k]));
                PolygonSet lower = _layers[k - 1].Lslices;
                PolygonSet enforcerSrc = _enforcers[k];
                bool hasEnforcer = enforcerSrc.Count > 0;
                PolygonSet covered = _covered[k];

                // 裁剪多边形缓存（偏移 = min(0, gap_xy) = 0，即下层 lslices；只落床时并入掩膜，有强制体时先留备份）。
                bool marginSet = false;
                PolygonSet margin = PolygonSet.Empty, marginAll = PolygonSet.Empty;
                void UpdateMargin()
                {
                    if (marginSet)
                    {
                        return;
                    }

                    marginSet = true;
                    margin = lower;
                    if (_s.BuildPlateOnly && covered.Count > 0)
                    {
                        if (hasEnforcer)
                        {
                            marginAll = margin;
                        }

                        margin = g.Union([margin, covered]);
                    }
                }

                long noInterface = long.MaxValue;
                foreach (NormalRegionSlice r in layer.Regions)
                {
                    noInterface = Math.Min(noInterface, r.ExternalWidthNm);
                }

                var contactParts = new List<PolygonSet>();
                foreach (NormalRegionSlice r in layer.Regions)
                {
                    PolygonSet d = g.Intersect(overhang, r.Slices);
                    if (d.Count == 0)
                    {
                        continue;
                    }

                    UpdateMargin();
                    contactParts.Add(g.Difference(d, margin));
                }

                PolygonSet enforcer = PolygonSet.Empty;
                if (hasEnforcer)
                {
                    enforcer = g.Difference(g.Intersect(layer.Lslices, enforcerSrc), g.Offset(lower, RoundNm(0.05 * noInterface), JoinKind.Square, DefaultMiter));
                    if (enforcer.Count > 0)
                    {
                        overhang = g.Union([overhang, enforcer]);
                        UpdateMargin();
                        contactParts.Add(g.Difference(enforcer, marginAll.Count > 0 ? marginAll : margin));
                    }
                }

                PolygonSet contact = g.Union(contactParts);
                if (contact.Count == 0 && overhang.Count == 0 && !_clearedOverhang[k])
                {
                    return (null, null);
                }

                if (NewLayer(k) is not ({ } c, var bridging))
                {
                    _dropped[k] = overhang;
                    return (null, null);
                }

                Fill(g, c, k, margin, marginAll, overhang, contact, enforcer, lower, noInterface);
                if (bridging is not null)
                {
                    bridging.Polygons = c.Polygons;
                    bridging.ContactPolygons = c.ContactPolygons;
                    bridging.OverhangPolygons = c.OverhangPolygons;
                    bridging.EnforcerPolygons = c.EnforcerPolygons;
                }

                return (c, bridging);
            }
            finally
            {
                _pool.Return(ws);
            }
        }

        // 筏接触层：接触区 = 第 0 层悬垂 ⊕ raft_expansion（斜接）；不裁下层、无强制区；层顶 raft_contact_top_z、层底 raft_interface_top_z。
        private NormalSupportLayer? RaftContact()
        {
            Slicing.RaftPlan raft = _s.Raft!;
            GeoWorkspace ws = _pool.Rent();
            try
            {
                var g = new SupportGeo(ws, _ct);
                PolygonSet overhang = g.UnionRings(Rings(_overhangs[0]));
                PolygonSet contact = _s.RaftExpansionNm > 0 ? g.Offset(overhang, _s.RaftExpansionNm, JoinKind.Miter, DefaultMiter) : overhang;
                if (contact.Count == 0 && overhang.Count == 0)
                {
                    return null;
                }

                var c = new NormalSupportLayer { ObjectLayerAbove = 0, PrintZNm = raft.ContactTopNm, BottomZNm = raft.InterfaceTopNm, HeightNm = raft.ContactHeightNm };
                if (_s.OrganicRaft)
                {
                    c.Polygons = contact;
                    c.ContactPolygons = contact;
                    c.OverhangPolygons = overhang;
                    return c;
                }

                Fill(g, c, 0, PolygonSet.Empty, PolygonSet.Empty, overhang, contact, PolygonSet.Empty, PolygonSet.Empty, 0);
                return c;
            }
            finally
            {
                _pool.Return(ws);
            }
        }

        // 接触层 Z（SM 1723）；自由层高 + 厚桥且本层有桥接挤出时另返回厚桥接触层（SM 1815–1847）。
        private (NormalSupportLayer Contact, NormalSupportLayer? Bridging)? NewLayer(int k)
        {
            NormalLayerInput layer = _layers[k];
            long printZ, bottomZ, height;
            NormalSupportLayer? bridging = null;
            if (_s.ZeroGapTop)
            {
                // 与被支撑层的下一层同步（层号 1 时层底为物体最低 Z <c>object_print_z_min</c>：无筏为 0，有筏为抬升）。
                printZ = layer.BottomNm;
                height = _layers[k - 1].HeightNm;
                bottomZ = k == 1 ? _layers[0].BottomNm : _layers[k - 2].TopNm;
                if (!_s.Synced)
                {
                    // 双精度影子值：print_z = 层底、层厚 = 下一层层厚、层底 = 再下一层 print_z（层号 1 时为物体最低 Z）。
                    var zg = new NormalSupportLayer { ObjectLayerAbove = k };
                    zg.SetZ(_zPrint[k] - _zHeight[k], k == 1 ? _layers[0].BottomNm / 1e6 : _zPrint[k - 2], _zHeight[k - 1]);
                    zg.PrintZNm = printZ;
                    zg.BottomZNm = bottomZ;
                    zg.HeightNm = height;
                    return (zg, null);
                }
            }
            else
            {
                if (_s.Synced)
                {
                    int synced = SyncTop(k);
                    printZ = _layers[synced].TopNm;
                    height = _layers[synced].HeightNm;
                }
                else
                {
                    printZ = layer.BottomNm - _s.TopGapNm;
                    height = 0;
                }

                bottomZ = printZ - height;
                Slicing.RaftPlan? raft = _s.Raft is { Layers: > 1 } r ? r : null;
                long minPrintZ = raft?.ContactTopNm ?? _s.FirstLayerHeightNm;
                if (!_s.Synced)
                {
                    // 自由层高按原版双精度求（print_z = 层底 − 顶 Z 距，层底 = print_z − 层厚）。
                    double pz = (_zPrint[k] - _zHeight[k]) - (_s.TopGapNm / 1e6);
                    double first = _s.FirstLayerHeightNm / 1e6;
                    if (pz < first - 1e-4)
                    {
                        return null;
                    }

                    double minPz = minPrintZ / 1e6;
                    var free = new NormalSupportLayer { ObjectLayerAbove = k };
                    if (pz < minPz + _minD)
                    {
                        free.SetZ(minPz, raft is null ? 0 : raft.InterfaceTopNm / 1e6, raft is null ? minPz : raft.ContactHeightNm / 1e6);
                    }
                    else
                    {
                        free.SetZ(pz, pz, 0);
                    }

                    printZ = free.PrintZNm;
                    bottomZ = free.BottomZNm;
                    height = free.HeightNm;
                    if (!(_s.ThickBridges && layer.BridgingHeightNm > 0))
                    {
                        return (free, null);
                    }
                }

                if (printZ < _s.FirstLayerHeightNm - EpsilonNm)
                {
                    return null; // 低于首层：原版静默丢弃；告警由调用方汇总。
                }

                // 抬到首层或筏接触层（N > 1 时低于筏接触层的接触层抬到筏接触层以扩大筏，SM 1769）。
                if (printZ < minPrintZ + _s.SupportLayerHeightMinNm)
                {
                    printZ = minPrintZ;
                    bottomZ = raft?.InterfaceTopNm ?? 0;
                    height = raft?.ContactHeightNm ?? minPrintZ;
                }

                // 普通接触层按普通流量打，但它支撑的是厚桥挤出：在 层顶 − 桥接层高 − 顶 Z 距 另出一层（只在自由层高）。
                if (_s.ThickBridges && !_s.Synced && layer.BridgingHeightNm > 0)
                {
                    long bz = layer.TopNm - layer.BridgingHeightNm - _s.TopGapNm;
                    if (bz >= minPrintZ)
                    {
                        if (printZ < minPrintZ + _s.SupportLayerHeightMinNm)
                        {
                            bz = minPrintZ;
                        }

                        if (bz < printZ - EpsilonNm)
                        {
                            // 落在首层高度时层厚取首层，否则层厚待定（中间层分配时定）。
                            bool onFirst = bz == _s.FirstLayerHeightNm;
                            bridging = new NormalSupportLayer
                            {
                                ObjectLayerAbove = k,
                                PrintZNm = bz,
                                BottomZNm = onFirst ? 0 : bz,
                                HeightNm = onFirst ? _s.FirstLayerHeightNm : 0,
                            };
                        }
                    }
                }
            }

            return (new NormalSupportLayer { ObjectLayerAbove = k, PrintZNm = printZ, BottomZNm = bottomZ, HeightNm = height }, bridging);
        }

        // 同步层高时接触层所在的物体层（SM 1679，顶部）：自下层起累加层厚直到 ≥ 间距，若少走一层更接近则退一层，取该层的下一层。
        private int SyncTop(int k)
        {
            long gap = _s.TopGapNm;
            long sum = 0;
            int lowerIdx = k - 1, last = k - 1;
            while (lowerIdx >= 0 && sum < gap)
            {
                last = lowerIdx;
                sum += _layers[lowerIdx].HeightNm;
                lowerIdx--;
            }

            if (Math.Abs(sum - _layers[last].HeightNm - gap) < Math.Abs(sum - gap))
            {
                last++;
            }

            return last > 0 ? last - 1 : last;
        }

        // 接触层多边形（SM 1827）。
        private void Fill(SupportGeo g, NormalSupportLayer c, int k, PolygonSet margin, PolygonSet marginAll, PolygonSet overhang, PolygonSet contact, PolygonSet enforcer, PolygonSet lower, long n)
        {
            long eSlice = (_s.FlowSpacingNm / 2) + SupportGrid.SliceExtraNm;
            PolygonSet? dense = null;
            PolygonSet Dense() => dense ??= g.Offset(g.Offset(lower, -RoundNm(n * 0.5), JoinKind.Square, DefaultMiter), RoundNm(n * 1.1), JoinKind.Square, DefaultMiter);
            SupportGrid Grid(PolygonSet support, PolygonSet trim) => new(support, trim, _s.GridSpacingNm, _s.GridAngleDeg, _s.FlowSpacingNm, _s.FrameOrigin, _s.Snug);

            c.ContactPolygons = Grid(contact, margin).Extract(g, SupportGrid.PropagateNm, true);
            bool reduce = !_s.Snug && k > 0 && !_s.ZeroGapTop;
            if (reduce)
            {
                PolygonSet d = g.Difference(overhang, Dense());
                if (d.Count > 0)
                {
                    d = g.Difference(g.Offset(d, RoundNm(n * 0.1), JoinKind.Miter, DefaultMiter), margin);
                    c.Polygons = Grid(g.Intersect(d, c.ContactPolygons), margin).Extract(g, eSlice, false);
                }
            }
            else
            {
                c.Polygons = Grid(contact, margin).Extract(g, eSlice, true);
            }

            if (enforcer.Count > 0 && marginAll.Count > 0 && k > 0)
            {
                SupportGrid eg = Grid(enforcer, marginAll);
                PolygonSet enfContact = eg.Extract(g, SupportGrid.PropagateNm, true);
                PolygonSet extra = PolygonSet.Empty;
                if (reduce)
                {
                    PolygonSet d = g.Difference(enforcer, Dense());
                    if (d.Count > 0)
                    {
                        d = g.Difference(g.Offset(d, RoundNm(n * 0.1), JoinKind.Miter, DefaultMiter), marginAll);
                        extra = Grid(g.Intersect(d, enfContact), marginAll).Extract(g, eSlice, false);
                    }
                }
                else
                {
                    extra = eg.Extract(g, eSlice, true);
                }

                c.Polygons = g.Union([c.Polygons, extra]);
            }

            c.OverhangPolygons = overhang;
            c.EnforcerPolygons = enforcer; // 原版最后以未经 grid 的强制区覆盖
        }

        // ---- 接触合并（SM 1980）----
        private List<NormalSupportLayer> Merge(List<NormalSupportLayer> layers)
        {
            NormalSupportLayer[] arr = [.. layers];
            Collections.StableSort.Sort(arr, Comparer<NormalSupportLayer>.Create(static (a, b) => a.PrintZNm.CompareTo(b.PrintZNm)));
            var outList = new List<NormalSupportLayer>();
            long minH = _s.SupportLayerHeightMinNm;
            int i = 0;
            int j = 0;
            while (j < arr.Length && arr[j].PrintZNm < _s.FirstLayerHeightNm + minH - EpsilonNm)
            {
                j++;
            }

            if (j > 0)
            {
                NormalSupportLayer dst = arr[0];
                for (int u = 1; u < j; u++)
                {
                    MergeInto(dst, arr[u]);
                }

                dst.SetZ(_s.FirstLayerHeightNm / 1e6, 0, _s.FirstLayerHeightNm / 1e6);
                outList.Add(dst);
            }

            i = j;
            while (i < arr.Length)
            {
                j = i + 1;
                long zmax = arr[i].PrintZNm + minH + EpsilonNm;
                while (j < arr.Length && arr[j].PrintZNm < zmax)
                {
                    j++;
                }

                for (int u = i + 1; u < j; u++)
                {
                    MergeInto(arr[i], arr[u]);
                }

                outList.Add(arr[i]);
                i = j;
            }

            return outList;
        }

        private void MergeInto(NormalSupportLayer dst, NormalSupportLayer src) => Geo(g =>
        {
            dst.Polygons = g.Union([dst.Polygons, src.Polygons]);
            dst.ContactPolygons = g.Union([dst.ContactPolygons, src.ContactPolygons]);
            dst.OverhangPolygons = g.Union([dst.OverhangPolygons, src.OverhangPolygons]);
            dst.EnforcerPolygons = g.Union([dst.EnforcerPolygons, src.EnforcerPolygons]);
            return PolygonSet.Empty;
        });

        // ---- 工具 ----
        private void ForLayers(int from, Action<int> body)
        {
            if (from >= _count)
            {
                return;
            }

            var errors = new Exception?[_n];
            Parallel.For(from, _count, _parallel, k =>
            {
                try
                {
                    body(k);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors[k] = ex;
                }
            });

            foreach (Exception? e in errors)
            {
                if (e is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e).Throw();
                }
            }
        }

        private PolygonSet Geo(Func<SupportGeo, PolygonSet> body)
        {
            GeoWorkspace ws = _pool.Rent();
            try
            {
                return body(new SupportGeo(ws, _ct));
            }
            finally
            {
                _pool.Return(ws);
            }
        }
    }

    private static bool Overlaps(SupportGeo g, PolygonSet a, PolygonSet b)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return false;
        }

        BoundingBox2 x = TreeGeometry.Box(a), y = TreeGeometry.Box(b);
        if (x.Max.X < y.Min.X || y.Max.X < x.Min.X || x.Max.Y < y.Min.Y || y.Max.Y < x.Min.Y)
        {
            return false;
        }

        return g.Intersect(a, b).Count > 0;
    }

    private static PolygonSet Single(Polygon p) => PolygonSet.Create([p]);

    private static List<Point2[]> Rings(List<Polygon> polys)
    {
        var rings = new List<Point2[]>();
        foreach (Polygon p in polys)
        {
            rings.AddRange(p.Rings());
        }

        return rings;
    }

    private static (long X, long Y) Size(BoundingBox2 b) => b.IsEmpty ? (0, 0) : (b.Max.X - b.Min.X, b.Max.Y - b.Min.Y);

    private static long RoundNm(double v) => (long)Math.Floor(v + 0.5);
}
