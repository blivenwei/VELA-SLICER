using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.Support;

/// <summary>
/// 有机树出线的设置。长度为 nm，角度为度，密度为 0～1。
/// 线宽与线距：基体用基体头的支撑线宽 l 与流线距 s，接触与界面用界面头的线宽与线距，过渡层为基体线宽、界面线距〔Lix Flow.cpp、SupportCommon.cpp〕，
/// 首层法兰用首层线宽 l₀ 与其线距 s₀〔Lix SupportCommon.cpp first_layer_flow〕。
/// </summary>
internal sealed record SupportPathSettings
{
    /// <summary>Bambu 版接触面角：逐层 ±45° 交替。</summary>
    public bool BambuInterfaceAngle { get; init; }

    public required long LineWidthNm { get; init; }

    public required long SpacingNm { get; init; }

    public required double SpacingMm { get; init; }

    public required long InterfaceLineWidthNm { get; init; }

    public required long InterfaceSpacingNm { get; init; }

    public required double InterfaceSpacingMm { get; init; }

    /// <summary>筏界面与筏接触层的线宽〔Lix SupportParameters.hpp raft_interface_flow〕。</summary>
    public required long RaftInterfaceLineWidthNm { get; init; }

    public required long RaftInterfaceSpacingNm { get; init; }

    public required double RaftInterfaceSpacingMm { get; init; }

    public required long FirstLayerLineWidthNm { get; init; }

    public required long FirstLayerSpacingNm { get; init; }

    public required double FirstLayerSpacingMm { get; init; }

    /// <summary>基体角 <c>support_angle</c>；<see cref="BaseGrid"/> 时奇数层取界面角〔Lix SupportCommon.cpp〕。</summary>
    public required double BaseAngleDeg { get; init; }

    /// <summary>
    /// 线位的参照原点：原版在物体坐标里出线，原点为物体中心。普通支撑在任务坐标里出线，取实例锚点 P_I；有机树、经典树在物体坐标里出线，取 (0,0)。
    /// </summary>
    public Point2 LineOrigin { get; init; }

    public required double InterfaceAngleDeg { get; init; }

    public required bool Interlaced { get; init; }

    /// <summary>
    /// snug 且界面写法显式为 <c>rectilinear</c>：界面层（及按界面角定向的过渡层）的角度为界面角 − 45°〔Lix SupportParameters.hpp，只对显式 rectilinear；auto 不转〕。
    /// </summary>
    public bool SnugRectilinearInterface { get; init; }

    public required bool BaseGrid { get; init; }

    public required double BaseDensity { get; init; }

    public required double TopInterfaceDensity { get; init; }

    public required double BottomInterfaceDensity { get; init; }

    /// <summary>过渡层密度〔Lix SupportCommon.cpp base_interface_density〕：有顶部界面或没有底部界面时取顶部密度，否则底部。</summary>
    public required double TransitionDensity { get; init; }

    /// <summary><c>raft_first_layer_density</c> / 100。</summary>
    public required double FirstLayerDensity { get; init; }

    /// <summary>基体写法为 default / none（树身为中空一圈）。</summary>
    /// <summary>树形支撑（<c>support_type</c> 为 tree 类）：支撑路径按原版树形支撑的写法擦嘴（<see cref="PathAttributes.TreeSupportWipe"/>）。</summary>
    public bool TreeSupportWipe { get; init; }

    public required bool HollowBase { get; init; }

    public required SupportFillPattern BasePattern { get; init; }

    public required SupportFillPattern ContactPattern { get; init; }

    public required SupportFillPattern TransitionPattern { get; init; }

    /// <summary><c>tree_support_wall_count</c> &gt; 0〔Lix SupportParameters.hpp with_sheath〕：非 default 基体先出一圈周边再填充。</summary>
    public required bool WithSheath { get; init; }

    /// <summary>有机树路径出的筏：筏层块（接触层除外）不计入支撑岛（<see cref="SupportArea.OutsideIslands"/>）。</summary>
    public bool RaftOutsideIslands { get; init; }

    /// <summary>
    /// 有机树路径出的筏基层：原版有机树强制护套，基体写法 default 时为 rectilinear〔Lix TreeSupport3D.cpp〕；
    /// null 为同 <see cref="BasePattern"/> 与 <see cref="WithSheath"/>。
    /// </summary>
    public SupportFillPattern? RaftBasePattern { get; init; }

    /// <summary>双圈门限（mm²；按岛中心线区域的面积比较）。</summary>
    public required double DoubleWallAreaMm2 { get; init; }

    public required bool TransitionPerimeter { get; init; }

    /// <summary>小支撑周边：基体类长度门限 2π·<c>small_support_perimeter_threshold</c>（nm；0 为不适用；按打基体的头取）。</summary>
    public required double SmallPerimeterLengthNm { get; init; }

    /// <summary>小支撑周边：界面类长度门限（同上，按打界面的头取）。</summary>
    public required double SmallPerimeterInterfaceLengthNm { get; init; }

    /// <summary>小支撑周边速度（mm/s）：基体类 / 界面类各一个（<c>small_support_perimeter_speed</c>，0 = 基准速度的 50%）。</summary>
    public required double SmallSpeedBaseMmS { get; init; }

    public required double SmallSpeedInterfaceMmS { get; init; }

    /// <summary>各头小支撑周边值不全相同时的按头表（null 为各头同值；P7 解析跟随当前后按头重判）。</summary>
    public SmallSupportHeads? SmallByHead { get; init; }

    public long ResolutionNm { get; init; }

    /// <summary>圆弧拟合：<c>enable_arc_fitting</c> 开且 <c>spiral_mode</c> 关时出线后的简化改为按 SUPPORT_RESOLUTION 拟合并简化〔Lix Layer.cpp〕。</summary>
    public bool ArcFitting { get; init; }

    internal const long SupportResolutionNm = 37_500;

    /// <summary>筏第 0 层角 <c>raft_angle_1st_layer</c>（度；由筏层数推导〔Lix SupportParameters.hpp〕）。</summary>
    public double RaftAngleFirstDeg { get; init; }

    /// <summary>筏基层角 <c>raft_angle_base</c>（度）。</summary>
    public double RaftAngleBaseDeg { get; init; }

    /// <summary>筏界面角 <c>raft_angle_interface</c>（度）；逐层按界面序号 ±45°（<c>raft_interface_angle</c>）。</summary>
    public double RaftAngleInterfaceDeg { get; init; }

    /// <summary>筏界面密度 min(1, s / (<c>support_interface_spacing</c> + s))，<c>support_ironing</c> 时取 1〔Lix SupportParameters.hpp〕。</summary>
    public double RaftInterfaceDensity { get; init; }

    /// <summary>筏界面写法：密度 &gt; 0.95 为 rectilinear，否则支撑基体写法〔Lix SupportParameters.hpp〕。</summary>
    public SupportFillPattern RaftInterfacePattern { get; init; }

    /// <summary>顶部界面层数 &gt; 0（筏接触层用接触写法，否则用筏界面写法〔Lix SupportCommon.cpp〕）。</summary>
    public bool TopInterfaceOn { get; init; }

    /// <summary>底部界面层数 &gt; 0〔Lix SupportCommon.cpp bottom_interfaces〕；为假时底部接触作基体用、取基体流。</summary>
    public bool BottomInterfaceOn { get; init; }

    /// <summary>支撑熨烫（<c>support_ironing</c> 且有顶部界面层）；null 为不熨烫。</summary>
    public SupportIroningSettings? Ironing { get; init; }
}

/// <summary>
/// 支撑熨烫的出线参数〔Lix SupportParameters.hpp〕：线宽 = 界面流线宽，厚度 = 物体层高 × <c>support_ironing_flow</c>%，
/// 线距 <c>support_ironing_spacing</c>，写法 rectilinear 或 concentric（<paramref name="Concentric"/>）。长度为 nm。
/// </summary>
internal sealed record SupportIroningSettings(long LineWidthNm, long HeightNm, long SpacingNm, bool Concentric);

/// <summary>
/// 有机树的出线〔Lix 对外行为：SupportCommon.cpp draw_perimeters / tree_supports_generate_paths、带护套填充、界面 / 过渡 / 基体 / 法兰〕。
/// 按原版阶段级行为自写，不逐函数对照。逐块（一个多边形、一种用途）生成。
/// <para>
/// 硬件安全偏离（只许多拦）：全部填充线的中心线裁在"该块 ⊖ l/2"之内，挤出足迹不越出组装后的支撑区（组装区已扣碰撞与物体间距）；
/// 原版填充器只内缩约 0.2 线距，足迹可越出区域约 0.1 mm。
/// </para>
/// </summary>
internal static class SupportToolpaths
{
    private const double SeamClip = 0.15;
    private const double AnchorTrigger = 3.0;
    private const double AnchorLength = 6.0;

    private const double FillInset = 0.4;
    private const double PerimeterInset = 0.5;

    /// <summary>极小闭运算（去缝）0.1 µm 级：SCALED_EPSILON 的对应量。</summary>
    private const long Epsilon = 100;

    /// <summary>一块支撑（物体层 <paramref name="layer"/>，层顶 <paramref name="topNm"/>，层厚 <paramref name="heightNm"/>）的出线单元，按块内规范序。
    /// <paramref name="interfaceId"/> 为交错写法的界面序号。坐标为任务坐标（参照实例）。</summary>
    internal static List<SupportPathUnit> Piece(
        Polygon piece, SupportAreaUse use, FilamentId? filament, int layer, long topNm, long heightNm, int interfaceId, SupportPathSettings ps, GeoWorkspace? ws, CancellationToken ct,
        bool bridging = false, SupportRaftKind raft = SupportRaftKind.None, bool transitionUp = false)
    {
        ArgumentNullException.ThrowIfNull(piece);
        ArgumentNullException.ThrowIfNull(ps);
        var g = new SupportGeo(ws, ct);
        var area = PolygonSet.Create([piece]);
        var units = new List<SupportPathUnit>();
        if (raft != SupportRaftKind.None)
        {
            Raft(g, area, filament, layer, heightNm, interfaceId, ps, raft, units);
        }
        else if (use == SupportAreaUse.Base)
        {
            if (layer == 0)
            {
                Flange(g, area, filament, heightNm, ps, units);
            }
            else if (ps.HollowBase)
            {
                TreeBody(g, area, filament, topNm, heightNm, ps, units);
            }
            else
            {
                FilledBase(g, area, filament, layer, heightNm, ps, units);
            }
        }
        else
        {
            Interface(g, area, use, filament, layer, heightNm, interfaceId, ps, units, bridging, transitionUp);
        }

        return units;
    }

    // ---- 支撑熨烫 ----

    /// <summary>
    /// 一层的支撑熨烫单元（排在本层其余单元之后）：熨烫区 = union_safety_offset(<paramref name="iron"/>)，上一支撑层层底 ≤ 本层层顶 + ε 时再减去它的支撑岛
    /// （<paramref name="upperIslands"/>，调用方已按此条件给出，否则为空）；逐块按熨烫写法出线：rectilinear 为满密度、重叠 0、不调线距、链接上限 3 × 线距，
    /// 角度 = 本层界面角（<c>support_interface_angle(interface_id)</c>），原版填充器设了层号（<c>f->layer_id = support_layer.id()</c>），
    /// 支撑层号 <paramref name="layerId"/> 为奇数时再 + 90°（Fill::_infill_direction 的层间交替）；concentric 为满密度同心环。角色 Ironing、熨烫流，用途记界面（随界面耗材打印）。
    /// </summary>
    internal static List<SupportPathUnit> Ironing(
        PolygonSet iron, PolygonSet upperIslands, FilamentId? filament, int layer, int interfaceId, int layerId, SupportPathSettings ps, GeoWorkspace? ws, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(iron);
        ArgumentNullException.ThrowIfNull(upperIslands);
        ArgumentNullException.ThrowIfNull(ps);
        var units = new List<SupportPathUnit>();
        if (ps.Ironing is not SupportIroningSettings ir || iron.Count == 0 || ir.SpacingNm <= 0 || ir.HeightNm <= 0 || ir.LineWidthNm <= 0)
        {
            return units; // 线距或厚度为 0：原版的填充器出不了线 / 挤出量为 0，这里不出
        }

        var g = new SupportGeo(ws, ct);
        PolygonSet area = g.Offset(g.Union([iron]), SupportCommon.MergeSafetyOffsetNm, JoinKind.Miter, 3.0); // union_safety_offset_ex（ClipperSafetyOffset = 10 nm）
        if (upperIslands.Count > 0 && area.Count > 0)
        {
            area = g.Difference(area, upperIslands);
        }

        double angle = InterfaceAngle(ps, interfaceId) + ((layerId & 1) != 0 ? 90.0 : 0.0);
        long linkMax = 3 * ir.SpacingNm; // f->link_max_length = scale_(3 · spacing)
        for (int i = 0; i < area.Count; i++)
        {
            PolygonSet piece = PolygonSet.Create([area[i]]);
            List<Point2[]> lines = ir.Concentric
                ? Infill.NarrowSolid.IroningConcentric(g.Infill, piece, ir.SpacingNm, ps.LineOrigin)
                : Infill.InfillGenerator.SupportRectilinear(g.Infill, piece, angle, ir.SpacingNm, 1.0, ps.LineOrigin, linkMax);
            foreach (Point2[] line in lines)
            {
                units.Add(new SupportPathUnit(SupportUnitKind.OpenLine, SupportAreaUse.Interface, filament,
                    [Path(line, false, ir.LineWidthNm, ir.HeightNm, ExtrusionRole.Ironing, layer == 0, ps, true)]));
            }
        }

        return units;
    }

    /// <summary>
    /// 接触环的出线单元（<see cref="ContactLoops"/>）：每条环线一条开放线，界面流线宽、本块层厚，角色 Support interface
    /// 〔Lix SupportCommon.cpp extrusion_entities_append_paths(erSupportMaterialInterface, flow)〕。
    /// </summary>
    internal static List<SupportPathUnit> ContactLoopUnits(IReadOnlyList<Point2[]> lines, FilamentId? filament, int layer, long heightNm, SupportPathSettings ps)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(ps);
        var units = new List<SupportPathUnit>(lines.Count);
        foreach (Point2[] line in lines)
        {
            if (line.Length >= 2)
            {
                units.Add(new SupportPathUnit(SupportUnitKind.OpenLine, SupportAreaUse.Interface, filament,
                    [Path(line, false, ps.InterfaceLineWidthNm, heightNm, ExtrusionRole.SupportInterface, layer == 0, ps, true)]));
            }
        }

        return units;
    }

    // ---- 筏〔Lix SupportCommon.cpp〕----

    private static void Raft(SupportGeo g, PolygonSet area, FilamentId? f, int layer, long h, int interfaceId, SupportPathSettings ps, SupportRaftKind raft, List<SupportPathUnit> units)
    {
        double interfaceAngle = ps.RaftAngleInterfaceDeg + ((interfaceId & 1) != 0 ? -45.0 : 45.0);
        switch (raft)
        {
            case SupportRaftKind.FirstLayer:
                // 筏第 0 层：带护套、岛内不重排，首层流；写法为筏界面写法。
                Flange(g, area, f, h, ps, ps.RaftAngleFirstDeg, units, ps.RaftInterfacePattern);
                break;
            case SupportRaftKind.Base:
                FilledBase(g, area, f, layer, h, ps.RaftBasePattern is SupportFillPattern rp ? ps with { WithSheath = true, BasePattern = rp } : ps, units, ps.RaftAngleBaseDeg);
                break;
            case SupportRaftKind.Interface:
            {
                // 筏界面层：不带护套，填充 closing(区域)；线宽线距为筏界面流。
                PolygonSet fill = g.Offset(g.Offset(area, Epsilon, JoinKind.Miter, 3.0), -Epsilon, JoinKind.Miter, 3.0);
                foreach (Point2[] line in PatternLines(g, ps.RaftInterfacePattern, fill, interfaceAngle, ps.RaftInterfaceSpacingNm, ps.RaftInterfaceSpacingMm, ps.RaftInterfaceDensity, ps))
                {
                    units.Add(new SupportPathUnit(SupportUnitKind.OpenLine, SupportAreaUse.Interface, f,
                        [Path(line, false, ps.RaftInterfaceLineWidthNm, h, ExtrusionRole.SupportInterface, layer == 0, ps, true)]));
                }

                break;
            }

            case SupportRaftKind.Contact:
            {
                // 筏接触层：不出周边；顶部界面层数为 0 时用筏界面写法，否则用接触写法。
                SupportFillPattern pattern = ps.TopInterfaceOn ? ps.ContactPattern : ps.RaftInterfacePattern;
                foreach (Point2[] line in PatternLines(g, pattern, area, interfaceAngle, ps.RaftInterfaceSpacingNm, ps.RaftInterfaceSpacingMm, ps.RaftInterfaceDensity, ps))
                {
                    units.Add(new SupportPathUnit(SupportUnitKind.OpenLine, SupportAreaUse.Interface, f,
                        [Path(line, false, ps.RaftInterfaceLineWidthNm, h, ExtrusionRole.SupportInterface, layer == 0, ps, true)]));
                }

                break;
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(raft));
        }
    }

    // ---- 树身 ----

    private static void TreeBody(SupportGeo g, PolygonSet area, FilamentId? f, long topNm, long h, SupportPathSettings ps, List<SupportPathUnit> units) =>
        TreeBody(g, area, f, h, ps, topNm > OrganicSupportSettings.DoubleWallHeightNm ? 0.0 : ps.DoubleWallAreaMm2, units);

    /// <summary>
    /// 原版 tree_supports_generate_paths（双圈门限 <paramref name="threshold"/> mm²；+∞ 为不出双圈）。有机树按层顶高度定门限（见上一重载），
    /// 经典树直接给门限；<paramref name="firstLayer"/> 为首层路径（经典树首层密度为 0 的落床基体，按首层流）。
    /// </summary>
    internal static void TreeBody(SupportGeo g, PolygonSet area, FilamentId? f, long h, SupportPathSettings ps, double threshold, List<SupportPathUnit> units, bool firstLayer = false)
    {
        long w = ps.LineWidthNm;
        foreach (Polygon center in Centers(g, area, w))
        {
            var paths = new List<ExtrusionPath>();
            bool doubled = false;
            int innerCount = 0;
            if (!double.IsPositiveInfinity(threshold) && Area(center) / 1e12 > threshold)
            {
                PolygonSet level2 = g.Offset(g.Offset(PolygonSet.Create([center]), -(3 * w / 2), JoinKind.Miter, 3.0), w / 2, JoinKind.Miter, 3.0);
                if (level2.Count > 0)
                {
                    // 内圈（带锚点）先、外圈（不带锚点）后（原版把外圈先放进集合，再整体倒序）。
                    var inner = new List<ExtrusionPath>();
                    for (int i = 0; i < level2.Count; i++)
                    {
                        inner.AddRange(Loops(g, level2[i], w, ps.SpacingNm, h, ExtrusionRole.Support, anchor: true, layerFirst: firstLayer, ps, interfaceRole: false));
                    }

                    inner.Reverse();
                    List<ExtrusionPath> outer = Loops(g, center, w, ps.SpacingNm, h, ExtrusionRole.Support, anchor: false, layerFirst: firstLayer, ps, interfaceRole: false);
                    outer.Reverse();
                    paths.AddRange(inner);
                    innerCount = inner.Count;
                    paths.AddRange(outer);
                    doubled = true;
                }
            }

            if (!doubled)
            {
                paths.AddRange(Loops(g, center, w, ps.SpacingNm, h, ExtrusionRole.Support, anchor: true, layerFirst: firstLayer, ps, interfaceRole: false));
            }

            if (paths.Count == 0)
            {
                continue;
            }

            if (doubled)
            {
                units.Add(new SupportPathUnit(SupportUnitKind.DoubleWall, SupportAreaUse.Base, f, paths));
            }
            else
            {
                foreach (ExtrusionPath p in paths)
                {
                    units.Add(new SupportPathUnit(SupportUnitKind.TreeLoop, SupportAreaUse.Base, f, [p]));
                }
            }
        }
    }

    private static List<Polygon> Centers(SupportGeo g, PolygonSet area, long w)
    {
        PolygonSet c = g.Offset(g.Offset(area, Epsilon, JoinKind.Miter, 3.0), -(Epsilon + (w / 2)), JoinKind.Miter, 3.0);
        var list = new List<Polygon>(c.Count);
        for (int i = 0; i < c.Count; i++)
        {
            list.Add(c[i]);
        }

        return list;
    }

    /// <summary>
    /// 一个中心线多边形的各圈（外轮廓与各孔，均逆时针）：
    /// 带锚点时为原版 tree_supports_generate_paths 的写法——从首顶点 p₀ 沿逆时针剪去 0.15·线距得缝点 q，在内缩一线宽的内圈（同类环：外轮廓配外轮廓、孔配孔）上找离 q 最近的点，
    /// 距离 &lt; 3·线宽时沿内圈截取长 6·线距 − 距离的一段作锚点；打印次序为锚点 → q → 逆时针一周回到 p₀。
    /// 不带锚点时为 draw_perimeters 的写法：从 p₀ 起逆时针一周，末端剪去 0.15·线距。均为开放路径。
    /// </summary>
    private static List<ExtrusionPath> Loops(
        SupportGeo g, Polygon center, long w, long spacing, long h, ExtrusionRole role, bool anchor, bool layerFirst, SupportPathSettings ps, bool interfaceRole)
    {
        var result = new List<ExtrusionPath>();
        double clip = SeamClip * spacing;
        PolygonSet candidates = anchor ? g.Offset(PolygonSet.Create([center]), -w, JoinKind.Miter, 1.2) : PolygonSet.Empty;
        int rings = 1 + center.HoleCount;
        for (int k = 0; k < rings; k++)
        {
            Point2[] ccw = k == 0 ? center.Outer.ToArray() : CcwHole(center.Hole(k - 1).ToArray());
            if (ccw.Length < 3)
            {
                continue;
            }

            List<Point2> pts;
            if (!anchor)
            {
                // p₀ → … → p₀，末端剪去 clip。
                var closed = new List<Point2>(ccw) { ccw[0] };
                pts = ClipEnd(closed, clip);
            }
            else
            {
                // 逆时针 p₀ → p₁ → … → p₀，起端剪去 clip：起点 q。
                var closed = new List<Point2>(ccw) { ccw[0] };
                List<Point2> loop = ClipStart(closed, clip);
                if (loop.Count < 2)
                {
                    continue;
                }

                Point2 q = loop[0];
                List<Point2> anchorPts = Anchor(candidates, k == 0, q, w, spacing);
                pts = new List<Point2>(anchorPts.Count + loop.Count);
                pts.AddRange(anchorPts);
                pts.AddRange(loop);
            }

            Dedup(pts);
            if (pts.Count < 2)
            {
                continue;
            }

            result.Add(Path(pts, false, w, h, role, layerFirst, ps, interfaceRole));
        }

        return result;
    }

    /// <summary>
    /// 锚点（按打印次序，不含缝点 q）：内圈中与本环同类（外轮廓 / 孔）的环上离 q 最近的点 c，|qc| &lt; 3w 时，从 c 沿内圈顺时针截取长 6·线距 − |qc|，
    /// 再倒序（打印时由远端逆时针走到 c，再接 q）。找不到时为空。
    /// </summary>
    private static List<Point2> Anchor(PolygonSet candidates, bool outer, Point2 q, long w, long spacing)
    {
        var none = new List<Point2>();
        double best = double.PositiveInfinity;
        Point2[]? bestRing = null;
        int bestEdge = -1;
        double bestT = 0;
        Point2 bestPoint = q;
        for (int i = 0; i < candidates.Count; i++)
        {
            Polygon p = candidates[i];
            int n = outer ? 1 : p.HoleCount;
            for (int r = 0; r < n; r++)
            {
                // 顺时针定向：外轮廓（规范逆时针）倒序；孔（规范顺时针）照用。
                Point2[] ring = outer ? Reversed(p.Outer.ToArray()) : p.Hole(r).ToArray();
                for (int e = 0; e < ring.Length; e++)
                {
                    Point2 a = ring[e], b = ring[(e + 1) % ring.Length];
                    double dx = b.X - a.X, dy = b.Y - a.Y;
                    double l2 = (dx * dx) + (dy * dy);
                    double t = l2 > 0 ? Math.Clamp((((q.X - a.X) * dx) + ((q.Y - a.Y) * dy)) / l2, 0, 1) : 0;
                    double px = a.X + (t * dx), py = a.Y + (t * dy);
                    double d2 = ((px - q.X) * (px - q.X)) + ((py - q.Y) * (py - q.Y));
                    if (d2 < best)
                    {
                        best = d2;
                        bestRing = ring;
                        bestEdge = e;
                        bestT = t;
                        bestPoint = new Point2(TreeGeometry.RoundNm(px), TreeGeometry.RoundNm(py));
                    }
                }
            }
        }

        double trigger = AnchorTrigger * w;
        if (bestRing is null || best >= trigger * trigger)
        {
            return none;
        }

        double remaining = (AnchorLength * spacing) - Math.Sqrt(best);
        var walk = new List<Point2> { bestPoint };
        int n2 = bestRing.Length;
        Point2 cur = bestPoint;
        int j = (bestEdge + 1) % n2;
        double first = TreeGeometry.Dist(cur, bestRing[j]);
        if (remaining <= first)
        {
            walk.Add(Along(cur, bestRing[j], remaining));
        }
        else
        {
            walk.Add(bestRing[j]);
            remaining -= first;
            cur = bestRing[j];
            for (int steps = 0; steps < n2 && remaining > 0; steps++)
            {
                int i = j;
                j = (j + 1) % n2;
                if (i == bestEdge)
                {
                    break; // 回到起始边
                }

                double l = TreeGeometry.Dist(cur, bestRing[j]);
                if (remaining <= l)
                {
                    walk.Add(Along(cur, bestRing[j], remaining));
                    break;
                }

                walk.Add(bestRing[j]);
                remaining -= l;
                cur = bestRing[j];
            }
        }

        _ = bestT;
        walk.Reverse();
        return walk;
    }

    // ---- 非 default 基体 ----

    private static void FilledBase(SupportGeo g, PolygonSet area, FilamentId? f, int layer, long h, SupportPathSettings ps, List<SupportPathUnit> units, double? angleDeg = null)
    {
        long w = ps.LineWidthNm;
        double angle = angleDeg ?? BaseAngle(ps, layer);
        if (!ps.WithSheath)
        {
            // 原版：不带护套时直接按基体写法填充 closing(区域)，不出周边〔Lix SupportCommon.cpp〕。
            PolygonSet fill = g.Offset(g.Offset(area, Epsilon, JoinKind.Miter, 3.0), -Epsilon, JoinKind.Miter, 3.0);
            foreach (Point2[] line in PatternLines(g, ps.BasePattern, fill, angle, ps.SpacingNm, ps.SpacingMm, ps.BaseDensity, ps))
            {
                units.Add(new SupportPathUnit(SupportUnitKind.OpenLine, SupportAreaUse.Base, f, [Path(line, false, w, h, ExtrusionRole.Support, false, ps, false)]));
            }

            return;
        }

        foreach (Polygon center in Centers(g, area, w))
        {
            // 护套周边是开放路径、可反向（原版 draw_perimeters 经 extrusion_entities_append_paths 缺省 can_reverse，不在 no_sort 集合里）〔Lix SupportCommon.cpp〕。
            foreach (ExtrusionPath p in Loops(g, center, w, ps.SpacingNm, h, ExtrusionRole.Support, anchor: false, layerFirst: false, ps, interfaceRole: false))
            {
                units.Add(new SupportPathUnit(SupportUnitKind.OpenLine, SupportAreaUse.Base, f, [p]));
            }

            PolygonSet fill = g.Offset(PolygonSet.Create([center]), -(long)(FillInset * ps.SpacingNm), JoinKind.Miter, 3.0);
            foreach (Point2[] line in PatternLines(g, ps.BasePattern, fill, angle, ps.SpacingNm, ps.SpacingMm, ps.BaseDensity, ps))
            {
                units.Add(new SupportPathUnit(SupportUnitKind.OpenLine, SupportAreaUse.Base, f, [Path(line, false, w, h, ExtrusionRole.Support, false, ps, false)]));
            }
        }
    }

    // ---- 首层法兰 ----

    private static void Flange(SupportGeo g, PolygonSet area, FilamentId? f, long h, SupportPathSettings ps, List<SupportPathUnit> units) =>
        Flange(g, area, f, h, ps, ps.InterfaceAngleDeg, units);

    /// <summary>
    /// 首层岛（带护套填充，填充角 <paramref name="angleDeg"/>）：有机树取界面角，经典树取 <c>support_angle</c>；
    /// 筏第 0 层取 <c>raft_angle_1st_layer</c> 与筏界面写法 <paramref name="pattern"/>。
    /// </summary>
    internal static void Flange(
        SupportGeo g, PolygonSet area, FilamentId? f, long h, SupportPathSettings ps, double angleDeg, List<SupportPathUnit> units, SupportFillPattern pattern = SupportFillPattern.Rectilinear)
    {
        long w = ps.FirstLayerLineWidthNm;
        long s = ps.FirstLayerSpacingNm;
        if (ps.FirstLayerDensity <= 0)
        {
            // 密度为 0 且带护套：按树身写法〔Lix SupportCommon.cpp〕。
            foreach (Polygon center in Centers(g, area, w))
            {
                foreach (ExtrusionPath p in Loops(g, center, w, s, h, ExtrusionRole.Support, anchor: true, layerFirst: true, ps, interfaceRole: false))
                {
                    units.Add(new SupportPathUnit(SupportUnitKind.TreeLoop, SupportAreaUse.Base, f, [p]));
                }
            }

            return;
        }

        foreach (Polygon center in Centers(g, area, w))
        {
            // 每岛先一圈周边（外轮廓在前、孔在后，均逆时针，从首顶点起、末端剪去 0.15·线距的开放路径），再在内缩 0.4·线距的区域里按直线写法填充；
            // 岛内不重排〔Lix SupportCommon.cpp draw_perimeters(expoly, clip_length)〕。
            var paths = Loops(g, center, w, s, h, ExtrusionRole.Support, anchor: false, layerFirst: true, ps, interfaceRole: false);

            if (paths.Count == 0)
            {
                continue;
            }

            PolygonSet fill = g.Offset(PolygonSet.Create([center]), -(long)(FillInset * s), JoinKind.Miter, 3.0);
            foreach (Point2[] line in PatternLines(g, pattern, fill, angleDeg, s, ps.FirstLayerSpacingMm, ps.FirstLayerDensity, ps))
            {
                paths.Add(Path(line, false, w, h, ExtrusionRole.Support, true, ps, false));
            }

            units.Add(new SupportPathUnit(SupportUnitKind.FirstLayerIsland, SupportAreaUse.Base, f, paths));
        }
    }

    // ---- 接触 / 界面 / 底部接触 / 过渡 ----

    private static void Interface(
        SupportGeo g, PolygonSet area, SupportAreaUse use, FilamentId? f, int layer, long h, int interfaceId, SupportPathSettings ps, List<SupportPathUnit> units,
        bool bridging = false, bool transitionUp = false)
    {
        // 桥接截面（SupportArea.Bridging）：圆截面、直径 = 层厚；线距与密度不变。
        // 过渡层为基体流线宽、界面流线距，接触与底部接触为界面流；顶部（底部）界面层数为 0 时顶部（底部）接触作基体用，为基体流线宽线距〔Lix SupportCommon.cpp〕。
        bool transition = use == SupportAreaUse.Transition;
        bool asBase = (use == SupportAreaUse.Interface && !ps.TopInterfaceOn) || (use == SupportAreaUse.BottomContact && !ps.BottomInterfaceOn);
        long w = bridging ? h : transition || asBase ? ps.LineWidthNm : ps.InterfaceLineWidthNm;
        CrossSection section = bridging ? CrossSection.Circle : CrossSection.RoundedRectangle;
        long s = asBase ? ps.SpacingNm : ps.InterfaceSpacingNm;
        double sMm = asBase ? ps.SpacingMm : ps.InterfaceSpacingMm;
        ExtrusionRole role = transition ? ExtrusionRole.SupportTransition : ExtrusionRole.SupportInterface;
        SupportFillPattern pattern = transition ? ps.TransitionPattern : ps.ContactPattern;
        double density = use switch
        {
            SupportAreaUse.Transition => ps.TransitionDensity,
            SupportAreaUse.BottomContact => ps.BottomInterfaceDensity,
            _ => ps.TopInterfaceDensity,
        };

        double angle = InterfaceAngle(ps, interfaceId);
        if (transition)
        {
            // 原版过渡角〔Lix SupportCommon.cpp〕：up 块（SupportArea.TransitionUp）取"界面角(本层序号 + 1) + 90°"（不论本层有无界面，交错写法时
            // 与只有过渡的层其上的界面平行，照原版）；其余与下一层基体垂直（基体角取 layer − 1 层的，0 层取 0 层的）。
            angle = transitionUp ? InterfaceAngle(ps, interfaceId + 1) + 90 : BaseAngle(ps, Math.Max(0, layer - 1)) + 90;
        }

        PolygonSet fill = area;
        if (!transition && ps.TransitionPerimeter)
        {
            PolygonSet perimeter = g.Offset(area, -(long)(PerimeterInset * s), JoinKind.Square, 2.0);
            for (int i = 0; i < perimeter.Count; i++)
            {
                int rings = 1 + perimeter[i].HoleCount;
                for (int k = 0; k < rings; k++)
                {
                    Point2[] ccw = k == 0 ? perimeter[i].Outer.ToArray() : CcwHole(perimeter[i].Hole(k - 1).ToArray());
                    if (ccw.Length >= 3)
                    {
                        units.Add(new SupportPathUnit(SupportUnitKind.ClosedPerimeter, use, f, [Path([.. ccw], true, w, h, role, layer == 0, ps, true, section)]));
                    }
                }
            }

            fill = g.Offset(area, -w, JoinKind.Square, 2.0);
        }

        foreach (Point2[] line in PatternLines(g, pattern, fill, angle, s, sMm, density, ps))
        {
            units.Add(new SupportPathUnit(SupportUnitKind.OpenLine, use, f, [Path(line, false, w, h, role, layer == 0, ps, !transition, section)]));
        }
    }

    /// <summary>
    /// 一块填充区按写法出线：支撑基体写法（<see cref="SupportBaseFill"/>）、网格写法（<see cref="Infill.InfillGenerator.SupportGrid"/>，接触 grid）、
    /// 蜂窝（<see cref="Infill.InfillGenerator.SupportHoneycomb"/>，基体 honeycomb）、同心（<see cref="Infill.NarrowSolid.SupportConcentric"/>）、
    /// 螺旋内收（<see cref="Infill.SpiralInsetPattern.SupportPaths"/>）或直线写法（<see cref="Infill.InfillGenerator.SupportRectilinear"/>）。
    /// 都照原版只按写法自身的内缩（基体写法 ⊖ coord_t(float(scale_(0.5·spacing)))，直线写法两圈），不另裁到"块 ⊖ 半个线宽"。
    /// </summary>
    internal static List<Point2[]> PatternLines(SupportGeo g, SupportFillPattern pattern, PolygonSet fill, double angle, long s, double sMm, double density, SupportPathSettings ps) => pattern switch
    {
        SupportFillPattern.SupportBase => SupportBaseFill.Lines(g, fill, angle, sMm, density, ps.LineOrigin),
        SupportFillPattern.Grid => Infill.InfillGenerator.SupportGrid(g.Infill, fill, angle, s, density, ps.LineOrigin),
        SupportFillPattern.Honeycomb => Infill.InfillGenerator.SupportHoneycomb(g.Infill, fill, angle, s, density, ps.LineOrigin),
        SupportFillPattern.Concentric => Infill.NarrowSolid.SupportConcentric(g.Infill, fill, s, density, ps.LineOrigin),
        SupportFillPattern.SpiralInset => Infill.SpiralInsetPattern.SupportPaths(g.Infill, fill, s, density),
        _ => Infill.InfillGenerator.SupportRectilinear(g.Infill, fill, angle, s, density, ps.LineOrigin),
    };

    private static double BaseAngle(SupportPathSettings ps, int layer) => ps.BaseGrid && layer % 2 == 1 ? ps.InterfaceAngleDeg : ps.BaseAngleDeg;

    /// <summary>原版 support_interface_angle〔Lix SupportParameters.hpp〕：交错 ±45°、snug 直线 −45°、网格取基体角，其余取界面角。</summary>
    private static double InterfaceAngle(SupportPathSettings ps, int interfaceId) =>
        ps.BambuInterfaceAngle ? ps.InterfaceAngleDeg + ((interfaceId & 1) != 0 ? -45.0 : 45.0) // 照 Bambu SupportParameters.hpp
        : ps.Interlaced ? ps.InterfaceAngleDeg + (interfaceId % 2 == 0 ? -45.0 : 45.0)
        : ps.SnugRectilinearInterface ? ps.InterfaceAngleDeg - 45.0
        : ps.ContactPattern == SupportFillPattern.Grid ? ps.BaseAngleDeg
        : ps.InterfaceAngleDeg;

    // ------------------------------------------------------------ 路径与足迹

    internal static ExtrusionPath Path(
        IReadOnlyList<Point2> pts, bool closed, long w, long h, ExtrusionRole role, bool firstLayer, SupportPathSettings ps, bool interfaceRole,
        CrossSection section = CrossSection.RoundedRectangle)
    {
        Point2[] arr = [.. pts];

        // 出线后的路径简化〔Lix posSimplifySupportPath：Layer.cpp〕：在求小支撑周边长度之前做，原版的长度判定在写出时按简化后的路径求（GCode.cpp）。
        // 开圆弧拟合时改为拟合并简化。
        PathArcs? arcs = null;
        if (ps.ArcFitting)
        {
            if (closed)
            {
                PathSimplification.Result? c = PathSimplification.ClosedFit(arr, null, 0, SupportPathSettings.SupportResolutionNm);
                arr = c?.Ring ?? arr;
                arcs = c?.Arcs;
            }
            else
            {
                arr = PathSimplification.OpenFit(arr, SupportPathSettings.SupportResolutionNm, out arcs);
            }
        }
        else
        {
            arr = closed ? PathSimplification.Closed(arr, null, 0, ps.ResolutionNm)?.Ring ?? arr : PathSimplification.Open(arr, ps.ResolutionNm);
        }

        double? small = null;
        double smallLength = interfaceRole ? ps.SmallPerimeterInterfaceLengthNm : ps.SmallPerimeterLengthNm;
        if (role != ExtrusionRole.Ironing && smallLength > 0 && Length(arr, closed) <= smallLength) // 熨烫不是支撑角色，不取小支撑周边速度〔Lix GCode.cpp〕
        {
            double v = interfaceRole ? ps.SmallSpeedInterfaceMmS : ps.SmallSpeedBaseMmS;
            small = v > 0 ? v : null;
        }

        // 树形支撑的支撑路径照原版擦嘴（熨烫不是支撑角色）〔Lix GCode.cpp is_tree && is_support〕。
        bool treeWipe = ps.TreeSupportWipe && role is ExtrusionRole.Support or ExtrusionRole.SupportInterface or ExtrusionRole.SupportTransition;
        return new ExtrusionPath(arr, closed, w, h, role, firstLayer, new PathAttributes(0, Section: section, TreeSupportWipe: treeWipe), null) { SmallSupportSpeedMmS = small, Arcs = arcs };
    }

    /// <summary>
    /// 按重叠的较低支撑层裁开一块的路径、降层厚〔Lix SupportCommon.cpp modulate_extrusion_by_overlapping_layers〕：
    /// 从最高的重叠层起，路径落在"该层区域之并 ⊕ 线宽/2"（线宽取本块第一条路径）内的部分层厚 = 本层 print_z − 该层 print_z、截面按矩形圆角重算，
    /// 其余照原样；各段按原路径的走向接回，裁开的路径在同一单元内为连续多段（原版 ExtrusionMultiPath，整体串接、可反向），单元记下块的层厚供层内排序。
    /// </summary>
    internal static List<SupportPathUnit> Modulate(List<SupportPathUnit> units, IReadOnlyList<SupportOverlap> overlaps, long printZ, SupportPathSettings ps, GeoWorkspace? ws, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(units);
        ArgumentNullException.ThrowIfNull(overlaps);
        if (overlaps.Count == 0 || units.Count == 0 || units[0].Paths.Count == 0)
        {
            return units;
        }

        var g = new SupportGeo(ws, ct);
        long half = units[0].Paths[0].WidthNm / 2;
        var trims = new PolygonSet[overlaps.Count];
        for (int i = 0; i < trims.Length; i++)
        {
            trims[i] = g.OffsetUnionEx(overlaps[i].Region, half, JoinKind.Miter, 3.0);
        }

        var result = new List<SupportPathUnit>(units.Count);
        foreach (SupportPathUnit u in units)
        {
            List<ExtrusionPath>? paths = null;
            for (int k = 0; k < u.Paths.Count; k++)
            {
                List<ExtrusionPath>? split = SplitByOverlaps(u.Paths[k], trims, overlaps, printZ, g, ps);
                if (split is not null && paths is null)
                {
                    paths = new List<ExtrusionPath>(u.Paths.Count + 2);
                    for (int j = 0; j < k; j++)
                    {
                        paths.Add(u.Paths[j]);
                    }
                }

                if (paths is not null)
                {
                    paths.AddRange(split ?? [u.Paths[k]]);
                }
            }

            result.Add(paths is null ? u : u with { Paths = paths, ItemHeightNm = u.Paths[0].HeightNm });
        }

        return result;
    }

    // 一条路径按各重叠层裁开；没有落在任何重叠层内的部分时为 null。
    private static List<ExtrusionPath>? SplitByOverlaps(ExtrusionPath p, PolygonSet[] trims, IReadOnlyList<SupportOverlap> overlaps, long printZ, SupportGeo g, SupportPathSettings ps)
    {
        Point2[] pts = p.Closed ? [.. p.Points, p.Points[0]] : p.Points.ToArray();
        var frags = new List<(Point2[] Pts, long H)>();
        List<Point2[]> rest = [pts];
        Infill.InfillGeometry clip = g.Infill;
        for (int i = 0; i < trims.Length && rest.Count > 0; i++)
        {
            List<Point2[]> inside = clip.ClipLinesInside(rest, trims[i]);
            if (inside.Count == 0)
            {
                continue;
            }

            rest = clip.ClipLinesOutside(rest, trims[i]);
            long h = printZ - overlaps[i].PrintZNm;
            foreach (Point2[] f in inside)
            {
                frags.Add((f, h));
            }
        }

        if (frags.Count == 0)
        {
            return null;
        }

        foreach (Point2[] f in rest)
        {
            frags.Add((f, -1));
        }

        // 接回原走向：各段首末点在原折线上的弧长位置，倒向的段翻过来，按起点位置排序（原版按端点就近接回）。
        var cum = new double[pts.Length];
        for (int i = 1; i < pts.Length; i++)
        {
            cum[i] = cum[i - 1] + Distance(pts[i - 1], pts[i]);
        }

        var ordered = new List<(double T, Point2[] Pts, long H)>(frags.Count);
        foreach ((Point2[] f, long h) in frags)
        {
            if (f.Length < 2)
            {
                continue;
            }

            // 取首段中点定位与走向：闭合路径的首点与闭合点重合，端点本身分不出弧长 0 与全长。
            Point2 mid = new((f[0].X + f[1].X) / 2, (f[0].Y + f[1].Y) / 2);
            (double t, int seg) = Param(pts, cum, mid);
            long dot = ((f[1].X - f[0].X) * (pts[seg].X - pts[seg - 1].X)) + ((f[1].Y - f[0].Y) * (pts[seg].Y - pts[seg - 1].Y));
            if (dot >= 0)
            {
                ordered.Add((t, f, h));
            }
            else
            {
                Point2[] r = Reversed(f);
                ordered.Add((Param(pts, cum, new Point2((r[0].X + r[1].X) / 2, (r[0].Y + r[1].Y) / 2)).T, r, h));
            }
        }

        Collections.StableSort.Sort(ordered, Comparer<(double T, Point2[] Pts, long H)>.Create(static (a, b) => a.T.CompareTo(b.T)));
        var result = new List<ExtrusionPath>(ordered.Count);
        foreach ((double _, Point2[] f, long h) in ordered)
        {
            bool reduced = h >= 0;
            bool interfaceRole = p.Role == ExtrusionRole.SupportInterface;
            result.Add(Path(f, false, p.WidthNm, reduced ? h : p.HeightNm, p.Role, p.FirstLayer, ps, interfaceRole, reduced ? CrossSection.RoundedRectangle : p.Attributes.Section));
        }

        return result;
    }

    // 点 q 在折线上的弧长位置（最近线段上的投影）与该线段的终点序号。
    private static (double T, int Seg) Param(Point2[] pts, double[] cum, Point2 q)
    {
        double best = double.MaxValue, t = 0;
        int seg = 1;
        for (int i = 1; i < pts.Length; i++)
        {
            double dx = pts[i].X - pts[i - 1].X, dy = pts[i].Y - pts[i - 1].Y, len2 = (dx * dx) + (dy * dy);
            double s = len2 > 0 ? Math.Clamp((((q.X - pts[i - 1].X) * dx) + ((q.Y - pts[i - 1].Y) * dy)) / len2, 0, 1) : 0;
            double ex = pts[i - 1].X + (s * dx) - q.X, ey = pts[i - 1].Y + (s * dy) - q.Y, d2 = (ex * ex) + (ey * ey);
            if (d2 < best)
            {
                best = d2;
                t = cum[i - 1] + (s * Math.Sqrt(len2));
                seg = i;
            }
        }

        return (t, seg);
    }

    private static double Distance(Point2 a, Point2 b) => Math.Sqrt(((double)(b.X - a.X) * (b.X - a.X)) + ((double)(b.Y - a.Y) * (b.Y - a.Y)));

    /// <summary>
    /// 一组路径的挤出足迹（各路径 ⊕ 线宽/2 之并）。圆弧按外切离散（偏大：作被检查的一方、作相交检查时偏严）；
    /// <paramref name="inscribed"/> 时按内接离散（偏小：作下方材料时偏严）。
    /// </summary>
    internal static PolygonSet Footprint(IEnumerable<ExtrusionPath> paths, GeoWorkspace? ws, CancellationToken ct, bool inscribed = false)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var parts = new List<PolygonSet>();
        var g = new SupportGeo(ws, ct);
        var ro = new RegionOptions { Workspace = ws, CancellationToken = ct };
        var oo = new OffsetOptions { Join = JoinKind.Round, ArcTolerance = 1000, Region = ro, ArcSide = inscribed ? ArcSide.Inscribed : ArcSide.Circumscribed };
        foreach (ExtrusionPath p in paths)
        {
            ct.ThrowIfCancellationRequested();
            Point2[] pts = p.Points.ToArray();
            parts.Add(RegionOps.OffsetPolylines(PolylineInput.FromLines([pts]), Math.Max(1, p.WidthNm / 2), p.Closed ? EndKind.Joined : EndKind.Round, oo));
        }

        return g.Union(parts);
    }

    /// <summary>一组单元的足迹。</summary>
    internal static PolygonSet Footprint(IEnumerable<SupportPathUnit> units, GeoWorkspace? ws, CancellationToken ct, bool inscribed = false)
    {
        ArgumentNullException.ThrowIfNull(units);
        var all = new List<ExtrusionPath>();
        foreach (SupportPathUnit u in units)
        {
            all.AddRange(u.Paths);
        }

        return Footprint(all, ws, ct, inscribed);
    }

    /// <summary>平移一个单元（平移复用的副本，任务坐标）。</summary>
    internal static SupportPathUnit Shift(SupportPathUnit u, long dx, long dy)
    {
        if (dx == 0 && dy == 0)
        {
            return u;
        }

        var paths = new List<ExtrusionPath>(u.Paths.Count);
        foreach (ExtrusionPath p in u.Paths)
        {
            Point2[] pts = p.Points.ToArray();
            for (int i = 0; i < pts.Length; i++)
            {
                pts[i] = new Point2(pts[i].X + dx, pts[i].Y + dy);
            }

            paths.Add(new ExtrusionPath(pts, p.Closed, p.WidthNm, p.HeightNm, p.Role, p.FirstLayer, p.Attributes, p.Source) { SmallSupportSpeedMmS = p.SmallSupportSpeedMmS, Arcs = p.Arcs?.Translate(dx, dy) });
        }

        return u with { Paths = paths };
    }

    // ------------------------------------------------------------ 折线工具

    internal static double Length(ReadOnlySpan<Point2> pts, bool closed)
    {
        double l = 0;
        for (int i = 1; i < pts.Length; i++)
        {
            l += TreeGeometry.Dist(pts[i - 1], pts[i]);
        }

        if (closed && pts.Length > 1)
        {
            l += TreeGeometry.Dist(pts[^1], pts[0]);
        }

        return l;
    }

    private static Point2 Along(Point2 a, Point2 b, double d)
    {
        double l = TreeGeometry.Dist(a, b);
        if (l <= 0)
        {
            return a;
        }

        double t = Math.Clamp(d / l, 0, 1);
        return new Point2(TreeGeometry.RoundNm(a.X + ((b.X - a.X) * t)), TreeGeometry.RoundNm(a.Y + ((b.Y - a.Y) * t)));
    }

    /// <summary>从折线起端剪去长度 <paramref name="clip"/>。</summary>
    private static List<Point2> ClipStart(List<Point2> pts, double clip)
    {
        var r = new List<Point2>(pts);
        r.Reverse();
        r = ClipEnd(r, clip);
        r.Reverse();
        return r;
    }

    internal static List<Point2> ClipEnd(List<Point2> pts, double clip)
    {
        var r = new List<Point2>(pts);
        double remaining = clip;
        while (r.Count >= 2 && remaining > 0)
        {
            Point2 last = r[^1], prev = r[^2];
            double l = TreeGeometry.Dist(prev, last);
            if (l > remaining)
            {
                r[^1] = Along(last, prev, remaining);
                break;
            }

            remaining -= l;
            r.RemoveAt(r.Count - 1);
        }

        return r;
    }

    private static void Dedup(List<Point2> pts)
    {
        for (int i = pts.Count - 1; i > 0; i--)
        {
            if (pts[i] == pts[i - 1])
            {
                pts.RemoveAt(i);
            }
        }
    }

    private static Point2[] CcwHole(Point2[] hole)
    {
        var r = new Point2[hole.Length];
        if (hole.Length == 0)
        {
            return r;
        }

        r[0] = hole[0];
        for (int i = 1; i < hole.Length; i++)
        {
            r[i] = hole[hole.Length - i];
        }

        return r;
    }

    private static Point2[] Reversed(Point2[] a)
    {
        var r = (Point2[])a.Clone();
        Array.Reverse(r);
        return r;
    }

    private static double Area(Polygon p) => TreeGeometry.Area(PolygonSet.Create([p]));
}
