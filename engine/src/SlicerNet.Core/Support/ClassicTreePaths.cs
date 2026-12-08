using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Support;

/// <summary>
/// 经典树出线的设置。长度为 nm，角度为度，密度为 0～1。公用部分（线宽、首层流、界面角、交错、写法、护套、双圈门限、简化、小周边速度）
/// 照原版与有机树同一 SupportParameters，取 <see cref="Common"/>；其中的 <see cref="SupportPathSettings.SpacingNm"/> 不用，线距逐层按层厚求。
/// </summary>
internal sealed record ClassicPathSettings
{
    public required SupportPathSettings Common { get; init; }

    public required int WallCount { get; init; }

    public required int ConfiguredWallCount { get; init; }

    /// <summary><c>with_infill</c>：基体写法不是 none / default。</summary>
    public required bool WithInfill { get; init; }

    /// <summary>基体写法为 lightning：基体按树身写法出线、另加闪电线。</summary>
    public bool LightningBase { get; init; }

    public required bool DefaultBasePattern { get; init; }

    public required long InterfaceSpacingNm { get; init; }

    public required long BottomInterfaceSpacingNm { get; init; }

    public required long BaseSpacingNm { get; init; }

    /// <summary><c>support_angle</c>（度）。</summary>
    public required double SupportAngleDeg { get; init; }

    public required long SlicingLayerHeightNm { get; init; }

    public required long BrimLineWidthNm { get; init; }

    public required long BrimSpacingNm { get; init; }

    public required long LoopClipNm { get; init; }
}

/// <summary>
/// 经典树的出线〔Lix TreeSupport.cpp 的填充辅助、_make_loops、make_perimeter_and_inner_brim、make_perimeter_and_infill 与 generate_toolpaths 的非筏部分〕：
/// 逐区域组按类型出线，层内再按原版 chain_and_reorder_extrusion_entities（无起点）排一次。
/// 树身与带护套填充是原版 SupportCommon 的同一函数，复用 <see cref="SupportToolpaths.TreeBody(SupportGeo, PolygonSet, FilamentId?, long, SupportPathSettings, double, List{SupportPathUnit})"/>
/// 与 <see cref="SupportToolpaths.Flange(SupportGeo, PolygonSet, FilamentId?, long, SupportPathSettings, double, List{SupportPathUnit})"/>。
/// 筏层与间隙层由 <see cref="RaftLayers"/> 出；闪电基体的树在成形后建（<see cref="ClassicTreeDraw"/>），这里取线。
/// </summary>
internal static class ClassicTreePaths
{
    /// <summary>一个支撑层（序号 <paramref name="layerId"/>，0 为首层）的出线单元，按原版层内次序。<paramref name="baseFilament"/> / <paramref
    /// name="interfaceFilament"/> 为基体类（含过渡）与界面类单元的逻辑耗材（null 为跟随当前）。</summary>
    internal static List<SupportPathUnit> Layer(
        ClassicDrawLayer layer, int layerId, ClassicPathSettings s, FilamentId? baseFilament, FilamentId? interfaceFilament, GeoWorkspace? ws, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(s);
        var g = new SupportGeo(ws, ct);
        SupportPathSettings ps = s.Common;
        long h = TreeGeometry.RoundNm(layer.Height / 0.000001);
        bool first = layerId == 0;
        long w = ps.LineWidthNm;

        // 流（原版 Flow(support_extrusion_width, ts_layer->height)）；界面流按界面头的线宽，密度按切片层高的界面流线距、线距按本层高。
        long sp = Infill.InfillSpacing.LineSpacingNm(w, h);
        long wi = ps.InterfaceLineWidthNm;
        long spI = Infill.InfillSpacing.LineSpacingNm(wi, h);
        double spMm = Walls.WallSpacing.LixSpacingF(w, h), spIMm = Walls.WallSpacing.LixSpacingF(wi, h);
        long spIfaceSlicing = Infill.InfillSpacing.LineSpacingNm(wi, s.SlicingLayerHeightNm);
        double interfaceDensity = Math.Min(1.0, (double)spIfaceSlicing / (s.InterfaceSpacingNm + spIfaceSlicing));
        double bottomInterfaceDensity = Math.Min(1.0, (double)spIfaceSlicing / (s.BottomInterfaceSpacingNm + spIfaceSlicing));
        long supportSpacing = s.BaseSpacingNm + sp;
        double supportDensity = Math.Min(1.0, (double)sp / supportSpacing);
        SupportPathSettings layerPs = ps with { SpacingNm = sp, SpacingMm = spMm };

        var ents = new List<SupportPathUnit>();
        foreach (ClassicAreaGroup group in layer.Groups)
        {
            ct.ThrowIfCancellationRequested();
            foreach (Polygon poly in ClipperValid(group.Area))
            {
                ct.ThrowIfCancellationRequested();
                double ifaceAngle = InterfaceAngle(ps, group.InterfaceId);
                PolygonSet polys = PolygonSet.Create([poly]);
                if (group.Type != ClassicAreaType.Base)
                {
                    if (first)
                    {
                        ExtrusionRole brimRole = group.Type == ClassicAreaType.Roof && !group.InterfaceAsBase ? ExtrusionRole.SupportInterface : ExtrusionRole.Support;
                        PolygonSet inner = ClassicGeo.OffsetEx(polys, -0.5f * s.BrimSpacingNm, JoinKind.Square);
                        foreach (Point2[] ring in MakeLoops(inner, s.WallCount, s.BrimSpacingNm))
                        {
                            ents.Add(LoopUnit(ring, s.BrimLineWidthNm, h, brimRole, true, s, Filament(brimRole, baseFilament, interfaceFilament)));
                        }

                        polys = ClassicGeo.OffsetEx(polys, -s.BrimSpacingNm);
                    }
                    else if (group.Type == ClassicAreaType.Roof1stLayer)
                    {
                        polys = ClassicGeo.OffsetEx(polys, (float)(0.5 * w));
                    }
                }

                switch (group.Type)
                {
                    case ClassicAreaType.Roof1stLayer:
                        // 顶部过渡层：一圈周边先、再按界面角直线填充（不重排集合）；用基体耗材。
                        AddGroup(ents, PerimeterAndInfill(g, poly, 1, wi, spI, spIMm, h, ExtrusionRole.SupportTransition, SupportFillPattern.Rectilinear, ifaceAngle, interfaceDensity, first, s),
                            SupportAreaUse.Transition, baseFilament, s);
                        break;
                    case ClassicAreaType.Floor:
                    {
                        // 底部界面：按界面写法直接填充（每条线一个实体），线距为界面流线距；作基体用时为过渡角色、支撑流线宽。
                        ExtrusionRole role = group.InterfaceAsBase ? ExtrusionRole.SupportTransition : ExtrusionRole.SupportInterface;
                        long fw = group.InterfaceAsBase ? w : wi;
                        SupportAreaUse use = group.InterfaceAsBase ? SupportAreaUse.Transition : SupportAreaUse.BottomContact;
                        for (int i = 0; i < polys.Count; i++)
                        {
                            foreach (Point2[] line in Fill(g, polys[i], ps.ContactPattern, ifaceAngle, spI, spIMm, bottomInterfaceDensity, ps))
                            {
                                ents.Add(new SupportPathUnit(SupportUnitKind.OpenLine, use, Filament(role, baseFilament, interfaceFilament),
                                    [SupportToolpaths.Path(line, false, fw, h, role, first, ps, role == ExtrusionRole.SupportInterface)]));
                            }
                        }

                        break;
                    }

                    case ClassicAreaType.Roof:
                        // 顶部界面：一圈周边先、再按界面写法填充（不重排集合）。
                        AddGroup(ents, PerimeterAndInfill(g, poly, 1, wi, spI, spIMm, h, ExtrusionRole.SupportInterface, ps.ContactPattern, ifaceAngle, interfaceDensity, first, s),
                            SupportAreaUse.Interface, interfaceFilament, s);
                        break;
                    default:
                        AddGroup(ents, BasePaths(g, group, poly, first, s, layerPs, sp, spMm, supportSpacing, supportDensity, h, baseFilament, layer.Lightning), SupportAreaUse.Base, baseFilament, s);
                        break;
                }
            }
        }

        return PreChain(ents);
    }

    /// <summary>
    /// 分组区域按原版 Clipper 语义取有效形状：孔洞下传（<see cref="ClassicTreeDraw"/>）照原版会把移动后的孔加到外轮廓之外，原版出线前
    /// 先对区域各环 <c>closing_ex</c> 等 Clipper 运算，外轮廓外的顺时针环在正向填充下不计入，等于没有这个孔〔Lix 3bd21e04 SupportCommon.cpp tree_supports_generate_paths〕。
    /// 本库区域内核不接受孔在外的多边形（树身中心线区域整块变空）。这里把外环与各孔按正向填充求并（Clipper1）：
    /// 结果仍是一块且孔数不变（孔都在里面）时原样返回，不改合法区域的输出；否则返回求并结果。
    /// </summary>
    private static List<Polygon> ClipperValid(ClassicArea area)
    {
        Polygon p = area.ToPolygon();
        if (area.Holes.Count == 0)
        {
            return [p];
        }

        var paths = new List<List<Geo.Region.Clipper.Clipper1.IntPoint>>(1 + area.Holes.Count) { Geo.Region.Clipper.Clipper1Ops.ToPath(area.Contour) };
        foreach (ClassicHole h in area.Holes)
        {
            paths.Add(Geo.Region.Clipper.Clipper1Ops.ToPath(h.Points));
        }

        PolygonSet united = Geo.Region.Clipper.Clipper1Ops.FromTree(
            Geo.Region.Clipper.Clipper1Ops.UnionTree(paths, Geo.Region.Clipper.Clipper1.PolyFillType.pftPositive).Childs);
        if (united.Count == 1 && united[0].HoleCount == p.HoleCount)
        {
            return [p];
        }

        var result = new List<Polygon>(united.Count);
        for (int i = 0; i < united.Count; i++)
        {
            result.Add(united[i]);
        }

        return result;
    }

    // ---- 筏 ----

    private const float RaftGripNm = 3_000_000f;

    /// <summary>
    /// 经典树的筏层与间隙层（支撑层 0 … <paramref name="lo"/> − 1，<paramref name="grid"/> 为含筏层与间隙层的支撑层网格）的出线，层内为原版追加次序（不重排）：
    /// <list type="number">
    /// <item>筏外形 = (物体层 0 的 lslices ∪ 最低树层的底盖 / 顶盖 / 基体) ⊕ 3 mm（斜接）。</item>
    /// <item>基层：层 0 另 ⊕ <c>raft_first_layer_expansion</c> 原值（−1 即内缩 1 mm），先出各环（外轮廓与孔，支撑用途），再 ⊖ 线距/2，rectilinear 90°、
    /// <c>raft_first_layer_density</c>；其后的基层 rectilinear 0°、密度 = 线距 / (<c>support_base_pattern_spacing</c> + 线距)。</item>
    /// <item>树底 = 最低树层的基体组之并（原版按 mm 数值作缩放坐标外扩，即 ⊕ 线宽数值 nm，实为并）；筏基区 = 筏外形 ∩ 树底，筏界面区 = 筏外形 − 筏基区。</item>
    /// <item>界面层（含接触层）：筏界面区 rectilinear 90°、界面密度、界面用途；筏基区同角、<c>raft_first_layer_density</c>、支撑用途。</item>
    /// <item>间隙层：树底各块 min(1, 墙数) 圈 + rectilinear 90°、界面密度。</item>
    /// </list>
    /// 线宽一律为 <c>support_line_width</c>，线距按各层层厚的支撑流。<paramref name="treeLayer0"/> 为最低的树层（支撑层 <paramref name="lo"/>，参照实例坐标）；只筏时为 null。
    /// <paramref name="obstacle"/> 为物体层 0 的外部障碍：筏外形、首层外形与树底先减去它 ⊕ 线宽/2（硬件安全偏离，只许多拦；原版不扣）。
    /// </summary>
    internal static List<SupportLayer> RaftLayers(
        LayerSet grid, RaftPlan raft, int lo, PolygonSet lslices0, ClassicDrawLayer? treeLayer0, ClassicPathSettings s, double firstLayerExpansionMm,
        PolygonSet obstacle, FilamentId? baseFilament, FilamentId? interfaceFilament, GeoWorkspace? ws, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(grid);
        ArgumentNullException.ThrowIfNull(raft);
        ArgumentNullException.ThrowIfNull(s);
        var g = new SupportGeo(ws, ct);
        SupportPathSettings ps = s.Common;
        long w = ps.LineWidthNm;

        var outline = new List<PolygonSet> { lslices0 };
        var treeBase = new List<Polygon>();
        if (treeLayer0 is not null)
        {
            foreach (List<ClassicArea> list in (List<ClassicArea>[])[treeLayer0.Floor, treeLayer0.Roof, treeLayer0.Base])
            {
                foreach (ClassicArea a in list)
                {
                    outline.Add(a.ToSet());
                }
            }

            foreach (ClassicAreaGroup group in treeLayer0.Groups)
            {
                if (group.Type == ClassicAreaType.Base)
                {
                    treeBase.Add(group.Area.ToPolygon());
                }
            }
        }

        // 障碍先 ⊕ 线宽/2：首层的环沿区域边界走、填充线端点可到边界，挤出半宽不得伸进障碍。
        PolygonSet grown = obstacle.Count == 0 ? obstacle : ClassicGeo.OffsetEx(obstacle, 0.5f * w);
        PolygonSet Safe(PolygonSet a) => grown.Count == 0 || a.Count == 0 ? a : ClassicGeo.DifferenceEx(a, grown);
        PolygonSet raftAreas = Safe(ClassicGeo.OffsetEx(ClassicGeo.UnionEx([.. outline]), RaftGripNm));
        PolygonSet firstNonRaftBase = Safe(ClassicGeo.OffsetEx(ClassicGeo.UnionEx(PolygonSet.Create(treeBase)), (float)(w * 1e-6)));
        PolygonSet raftBase = ClassicGeo.IntersectEx(raftAreas, firstNonRaftBase);
        PolygonSet raftInterface = ClassicGeo.DifferenceEx(raftAreas, raftBase);
        long spIfaceSlicing = Infill.InfillSpacing.LineSpacingNm(w, s.SlicingLayerHeightNm);
        double interfaceDensity = Math.Min(1.0, (double)spIfaceSlicing / (s.InterfaceSpacingNm + spIfaceSlicing));

        var result = new List<SupportLayer>(lo);
        for (int k = 0; k < lo; k++)
        {
            ct.ThrowIfCancellationRequested();
            LayerSpec spec = grid[k];
            long top = spec.TopNm, h = spec.ThicknessNm;
            if (raft.Layers == 1 && k == 1)
            {
                // 一层筏的界面层（原版层表第 1 层，顶 = 首层高 + 界面层厚，可高过物体首层底）：出线按原版层顶与层厚。
                top = raft.ContactTopNm + raft.InterfaceHeightNm;
                h = raft.InterfaceHeightNm;
            }

            long sp = Infill.InfillSpacing.LineSpacingNm(w, h);
            double spMm = Walls.WallSpacing.LixSpacingF(w, h);
            bool first = k == 0;
            var ents = new List<SupportPathUnit>();
            var areas = new List<SupportArea>();
            if (k < raft.BaseLayers)
            {
                PolygonSet area = raftAreas;
                double angle = 0.0, density = Math.Min(1.0, (double)sp / (s.BaseSpacingNm + sp));
                if (first)
                {
                    area = Safe(ClassicGeo.OffsetEx(raftAreas, (float)(firstLayerExpansionMm * 1e6)));
                    for (int i = 0; i < area.Count; i++)
                    {
                        foreach (Point2[] ring in area[i].Rings())
                        {
                            if (ring.Length >= 3)
                            {
                                ents.Add(LoopUnit(ring, w, h, ExtrusionRole.Support, true, s, baseFilament));
                            }
                        }
                    }

                    areas.Add(new SupportArea(SupportAreaUse.Base, area, baseFilament) { Raft = SupportRaftKind.FirstLayer });
                    area = ClassicGeo.OffsetEx(area, (float)(-sp / 2.0));
                    angle = 90.0;
                    density = ps.FirstLayerDensity;
                }
                else
                {
                    areas.Add(new SupportArea(SupportAreaUse.Base, area, baseFilament) { Raft = SupportRaftKind.Base });
                }

                AddLines(g, ents, area, angle, sp, spMm, density, w, h, ExtrusionRole.Support, SupportAreaUse.Base, baseFilament, first, ps);
            }
            else if (k < raft.Layers)
            {
                AddLines(g, ents, raftInterface, 90.0, sp, spMm, interfaceDensity, w, h, ExtrusionRole.SupportInterface, SupportAreaUse.Interface, interfaceFilament, first, ps);
                AddLines(g, ents, raftBase, 90.0, sp, spMm, ps.FirstLayerDensity, w, h, ExtrusionRole.Support, SupportAreaUse.Base, baseFilament, first, ps);
                SupportRaftKind kind = k == raft.Layers - 1 ? SupportRaftKind.Contact : SupportRaftKind.Interface;
                if (raftInterface.Count > 0)
                {
                    areas.Add(new SupportArea(SupportAreaUse.Interface, raftInterface, interfaceFilament) { Raft = kind });
                }

                if (raftBase.Count > 0)
                {
                    areas.Add(new SupportArea(SupportAreaUse.Base, raftBase, baseFilament) { Raft = SupportRaftKind.Base });
                }
            }
            else
            {
                for (int i = 0; i < firstNonRaftBase.Count; i++)
                {
                    AddGroup(ents, PerimeterAndInfill(g, firstNonRaftBase[i], Math.Min(1, s.WallCount), w, sp, spMm, h, ExtrusionRole.Support, SupportFillPattern.Rectilinear, 90.0,
                        interfaceDensity, false, s), SupportAreaUse.Base, baseFilament, s);
                }

                if (firstNonRaftBase.Count > 0)
                {
                    areas.Add(new SupportArea(SupportAreaUse.Base, firstNonRaftBase, baseFilament));
                }
            }

            if (ents.Count > 0)
            {
                var units = new List<SupportPathUnit>(ents.Count);
                foreach (SupportPathUnit u in ents)
                {
                    units.Add(u with { PreChained = true });
                }

                result.Add(new SupportLayer(k, top, h, areas) { Units = units });
            }
        }

        return result;
    }

    private static void AddLines(
        SupportGeo g, List<SupportPathUnit> ents, PolygonSet area, double angleDeg, long sp, double spMm, double density, long w, long h, ExtrusionRole role, SupportAreaUse use, FilamentId? f,
        bool first, SupportPathSettings ps)
    {
        for (int i = 0; i < area.Count; i++)
        {
            foreach (Point2[] line in Fill(g, area[i], SupportFillPattern.Rectilinear, angleDeg, sp, spMm, density, ps))
            {
                ents.Add(new SupportPathUnit(SupportUnitKind.OpenLine, use, f, [SupportToolpaths.Path(line, false, w, h, role, first, ps, role == ExtrusionRole.SupportInterface)]));
            }
        }
    }

    // ------------------------------------------------------------ 基体

    private static List<ExtrusionPath> BasePaths(
        SupportGeo g, ClassicAreaGroup group, Polygon poly, bool first, ClassicPathSettings s, SupportPathSettings layerPs, long sp, double spMm, long supportSpacing, double supportDensity,
        long h, FilamentId? f, Infill.Lightning.LightningLayer? lightning)
    {
        SupportPathSettings ps = s.Common;
        var area = PolygonSet.Create([poly]);
        var units = new List<SupportPathUnit>();
        if (first)
        {
            // 落床的基体：首层流、直线写法、support_angle，带护套填充（密度 raft_first_layer_density）；密度为 0 时按树身写法（首层流，双圈门限照常）。
            if (ps.FirstLayerDensity <= 0)
            {
                SupportToolpaths.TreeBody(g, area, f, h, ps with { LineWidthNm = ps.FirstLayerLineWidthNm, SpacingNm = ps.FirstLayerSpacingNm, SpacingMm = ps.FirstLayerSpacingMm }, ps.DoubleWallAreaMm2, units, firstLayer: true);
            }
            else
            {
                SupportToolpaths.Flange(g, area, f, h, ps, s.SupportAngleDeg, units);
            }

            return Flatten(units);
        }

        bool needInfill = s.WithInfill && (!s.DefaultBasePattern || group.NeedInfill);
        if (needInfill && !s.LightningBase)
        {
            // 够厚时可不出墙（offset(poly, −1.5·支撑间距) 为空才至少一圈）；有填充时不加额外墙。
            int minWall = ClassicGeo.OffsetPolys(area, -(float)(supportSpacing * 1.5), JoinKind.Miter, 3.0).Count == 0 ? 1 : 0;
            long fillSpacing = TreeGeometry.RoundNm(supportSpacing * supportDensity);
            double supportSpacingMm = (s.BaseSpacingNm * Walls.WallSpacing.ScalingFactor) + spMm; // 原版 coordf_t support_spacing / support_density
            double supportDensityMm = Math.Min(1.0, spMm / supportSpacingMm); // 原版同一 double 密度用于线距与 FillParams.density
            double fillSpacingMm = supportSpacingMm * supportDensityMm;
            return PerimeterAndInfill(g, poly, Math.Max(minWall, s.WallCount), ps.LineWidthNm, sp, spMm, h, ExtrusionRole.Support, ps.BasePattern, s.SupportAngleDeg, supportDensityMm, false, s,
                fillSpacing, fillSpacingMm);
        }

        // 树身写法：need_extra_wall 且墙数配置为 0 时处处双圈。
        double threshold = group.NeedExtraWall && s.ConfiguredWallCount == 0 ? 0.0 : ps.DoubleWallAreaMm2;
        SupportToolpaths.TreeBody(g, area, f, h, layerPs, threshold, units);
        List<ExtrusionPath> result = Flatten(units);
        if (lightning is not null)
        {
            result.AddRange(LightningLines(g, lightning, area, sp, h, ps));
        }

        return result;
    }

    /// <summary>闪电基体的填充线〔Lix 3bd21e04 TreeSupport.cpp〕：本区域内缩一个流线距后逐块取本层闪电树的折线（分叉端不收回），删去短于 1 mm 的，串接（无起点）后接在树身路径之后。树在物体坐标（原点 <see
    /// cref="SupportPathSettings.LineOrigin"/>）里生成。</summary>
    private static List<ExtrusionPath> LightningLines(SupportGeo g, Infill.Lightning.LightningLayer lightning, PolygonSet area, long sp, long h, SupportPathSettings ps)
    {
        Point2 o = ps.LineOrigin;
        Infill.InfillGeometry geo = g.Infill;
        var result = new List<ExtrusionPath>();
        PolygonSet inner = ClassicGeo.OffsetEx(area, -sp);
        for (int i = 0; i < inner.Count; i++)
        {
            PolygonSet local = Shift(PolygonSet.Create([inner[i]]), -o.X, -o.Y);
            var kept = new List<Point2[]>();
            foreach (Point2[] line in lightning.ToLines(geo, local, 0))
            {
                if (PolylineLength(line) >= 1_000_000)
                {
                    var world = new Point2[line.Length];
                    for (int j = 0; j < line.Length; j++)
                    {
                        world[j] = new Point2(line[j].X + o.X, line[j].Y + o.Y);
                    }

                    kept.Add(world);
                }
            }

            foreach (Point2[] line in kept.Count > 1 ? ShortestPath.ChainPolylines(kept) : kept)
            {
                result.Add(SupportToolpaths.Path(line, false, ps.LineWidthNm, h, ExtrusionRole.Support, false, ps, false));
            }
        }

        return result;
    }

    private static double PolylineLength(Point2[] line)
    {
        double l = 0;
        for (int i = 1; i < line.Length; i++)
        {
            double dx = line[i].X - line[i - 1].X, dy = line[i].Y - line[i - 1].Y;
            l += Math.Sqrt((dx * dx) + (dy * dy));
        }

        return l;
    }

    private static PolygonSet Shift(PolygonSet s, long dx, long dy)
    {
        var list = new List<(Point2[] Outer, Point2[][] Holes)>(s.Count);
        for (int i = 0; i < s.Count; i++)
        {
            Polygon p = s[i];
            var holes = new Point2[p.HoleCount][];
            for (int k = 0; k < holes.Length; k++)
            {
                holes[k] = Move(p.Hole(k), dx, dy);
            }

            list.Add((Move(p.Outer, dx, dy), holes));
        }

        return list.Count == 0 ? PolygonSet.Empty : PolygonSet.Create(list);

        static Point2[] Move(ReadOnlySpan<Point2> ring, long dx, long dy)
        {
            var r = new Point2[ring.Length];
            for (int i = 0; i < ring.Length; i++)
            {
                r[i] = new Point2(ring[i].X + dx, ring[i].Y + dy);
            }

            return r;
        }
    }

    // ---- 周边与填充 ----

    /// <summary>
    /// 原版 make_perimeter_and_infill（loops 先，infill_first = false）：周边区 = 区域 ⊖ s/2（方角），填充区 = 区域 ⊖ 墙数·s（方角）逐块填充；
    /// 墙数为 0 时周边区扣掉各块填充线包围盒（沿主方向外扩 10 mm 再 ⊕ w/2），去掉 ⊖ w 为空的小块；再按 <see cref="MakeLoops"/> 出圈，圈在填充之前。
    /// <paramref name="fillSpacing"/> 为填充器线距（缺省为流线距）。
    /// </summary>
    private static List<ExtrusionPath> PerimeterAndInfill(
        SupportGeo g, Polygon area, int wallCount, long w, long sp, double spMm, long h, ExtrusionRole role, SupportFillPattern pattern, double angleDeg, double density, bool first,
        ClassicPathSettings s, long fillSpacing = 0, double fillSpacingMm = 0)
    {
        SupportPathSettings ps = s.Common;
        bool interfaceRole = role == ExtrusionRole.SupportInterface;
        var set = PolygonSet.Create([area]);
        PolygonSet perimeterArea = ClassicGeo.OffsetEx(set, -0.5f * sp, JoinKind.Square);
        PolygonSet toInfill = ClassicGeo.OffsetEx(set, -(float)wallCount * sp, JoinKind.Square);
        var fills = new List<ExtrusionPath>();
        var boxes = new List<(long MinX, long MinY, long MaxX, long MaxY)>();
        for (int i = 0; i < toInfill.Count; i++)
        {
            List<Point2[]> lines = Fill(g, toInfill[i], pattern, angleDeg, fillSpacing > 0 ? fillSpacing : sp, fillSpacing > 0 ? fillSpacingMm : spMm, density, ps);
            boxes.Add(Box(lines, ps.LineOrigin));
            foreach (Point2[] line in lines)
            {
                fills.Add(SupportToolpaths.Path(line, false, w, h, role, first, ps, interfaceRole));
            }
        }

        if (wallCount == 0)
        {
            double a = angleDeg * Math.PI / 180.0;
            long ext = 10_000_000;
            foreach ((long minX, long minY, long maxX, long maxY) in boxes)
            {
                bool alongX = Math.Cos(a) >= Math.Sin(a);
                long x0 = alongX ? minX - ext : minX, x1 = alongX ? maxX + ext : maxX;
                long y0 = alongX ? minY : minY - ext, y1 = alongX ? maxY : maxY + ext;
                PolygonSet rect = ClassicGeo.OffsetEx(PolygonSet.Create([Polygon.CreateLight([new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1)], [])]), (float)(0.5 * w));
                perimeterArea = ClassicGeo.DifferenceEx(perimeterArea, rect);
            }

            var kept = new List<Polygon>();
            for (int i = 0; i < perimeterArea.Count; i++)
            {
                if (ClassicGeo.OffsetEx(PolygonSet.Create([perimeterArea[i]]), -w).Count > 0)
                {
                    kept.Add(perimeterArea[i]);
                }
            }

            perimeterArea = PolygonSet.Create(kept);
        }

        var result = new List<ExtrusionPath>();
        foreach (Point2[] ring in MakeLoops(perimeterArea, wallCount, sp))
        {
            result.Add(SupportToolpaths.Path(ring, true, w, h, role, first, ps, interfaceRole));
        }

        result.AddRange(fills);
        return result;
    }

    /// <summary>原版 _make_loops：待处理表起初为各块（原序）；每次取表首，先记下它的外轮廓与各孔（孔为顺时针），深度 + 1 &lt; 墙数时把 offset2_ex(−1.4·s, +0.4·s)
    /// 的各块依次插到表首（于是倒序、深度优先）。顶点数 &lt; 3 的环不出。</summary>
    private static List<Point2[]> MakeLoops(PolygonSet areas, int wallCount, long sp)
    {
        var loops = new List<Point2[]>();
        var list = new LinkedList<(Polygon Area, int Depth)>();
        for (int i = 0; i < areas.Count; i++)
        {
            list.AddLast((areas[i], 0));
        }

        float shrink = (float)(-1.4 * (float)sp), grow = (float)(0.4 * (float)sp);
        while (list.First is { } node)
        {
            (Polygon area, int depth) = node.Value;
            foreach (Point2[] ring in area.Rings())
            {
                if (ring.Length >= 3)
                {
                    loops.Add(ring);
                }
            }

            if (depth + 1 < wallCount)
            {
                PolygonSet next = ClassicGeo.Offset2Ex(PolygonSet.Create([area]), shrink, grow);
                for (int i = 0; i < next.Count; i++)
                {
                    list.AddFirst((next[i], depth + 1));
                }
            }

            list.Remove(node);
        }

        return loops;
    }

    // ---- 层内次序（原版 chain_and_reorder_extrusion_entities，无起点） ----

    private static List<SupportPathUnit> PreChain(List<SupportPathUnit> ents)
    {
        List<(int Index, bool Reverse)> chain = ShortestPath.GreedyConstrained(
            (i, firstPoint) =>
            {
                Point2 p = firstPoint ? Head(ents[i]) : Tail(ents[i]);
                return (p.X, p.Y);
            },
            i => ents[i].Kind is SupportUnitKind.OpenLine or SupportUnitKind.Loop,
            ents.Count,
            null);
        var result = new List<SupportPathUnit>(ents.Count);
        foreach ((int index, bool reverse) in chain)
        {
            SupportPathUnit u = ents[index];
            if (reverse && u.Kind == SupportUnitKind.OpenLine)
            {
                ExtrusionPath p = u.Paths[0];
                Point2[] pts = p.Points.ToArray();
                Array.Reverse(pts);
                u = u with { Paths = [new ExtrusionPath(pts, false, p.WidthNm, p.HeightNm, p.Role, p.FirstLayer, p.Attributes, p.Source) { SmallSupportSpeedMmS = p.SmallSupportSpeedMmS, Arcs = p.Arcs }] };
            }

            result.Add(u with { PreChained = true });
        }

        return result;
    }

    private static Point2 Head(SupportPathUnit u) => u.Paths[0].Points[0];

    private static Point2 Tail(SupportPathUnit u)
    {
        ExtrusionPath p = u.Paths[^1];
        return p.Closed ? p.Points[0] : p.Points[^1];
    }

    // ------------------------------------------------------------ 工具

    private static void AddGroup(List<SupportPathUnit> ents, List<ExtrusionPath> paths, SupportAreaUse use, FilamentId? f, ClassicPathSettings s)
    {
        if (paths.Count > 0)
        {
            ents.Add(new SupportPathUnit(SupportUnitKind.Group, use, f, paths) { LoopClipNm = s.LoopClipNm });
        }
    }

    private static SupportPathUnit LoopUnit(Point2[] ring, long w, long h, ExtrusionRole role, bool first, ClassicPathSettings s, FilamentId? f) =>
        new(SupportUnitKind.Loop, role == ExtrusionRole.SupportInterface ? SupportAreaUse.Interface : SupportAreaUse.Base, f,
            [SupportToolpaths.Path(ring, true, w, h, role, first, s.Common, role == ExtrusionRole.SupportInterface)])
        {
            LoopClipNm = s.LoopClipNm,
        };

    private static List<ExtrusionPath> Flatten(List<SupportPathUnit> units)
    {
        var paths = new List<ExtrusionPath>();
        foreach (SupportPathUnit u in units)
        {
            paths.AddRange(u.Paths);
        }

        return paths;
    }

    private static FilamentId? Filament(ExtrusionRole role, FilamentId? baseFilament, FilamentId? interfaceFilament) =>
        role == ExtrusionRole.SupportInterface ? interfaceFilament : baseFilament;

    /// <summary>一块填充（原版 fill_expolygon_generate_paths：一块一面，填充失败不出线；dont_adjust，不按层转角）。不足两点的线不出。</summary>
    private static List<Point2[]> Fill(SupportGeo g, Polygon area, SupportFillPattern pattern, double angleDeg, long spacing, double spacingMm, double density, SupportPathSettings ps)
    {
        var lines = new List<Point2[]>();
        foreach (Point2[] line in SupportToolpaths.PatternLines(g, pattern, PolygonSet.Create([area]), angleDeg, spacing, spacingMm, density, ps))
        {
            if (line.Length >= 2)
            {
                lines.Add(line);
            }
        }

        return lines;
    }

    /// <summary>填充线的包围盒；没有线时为原版缺省的未定义盒（min = max = 原点，原点为物体坐标原点，即 <see cref="SupportPathSettings.LineOrigin"/>）。</summary>
    private static (long, long, long, long) Box(List<Point2[]> lines, Point2 origin)
    {
        if (lines.Count == 0)
        {
            return (origin.X, origin.Y, origin.X, origin.Y);
        }

        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2[] line in lines)
        {
            foreach (Point2 p in line)
            {
                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
            }
        }

        return (minX, minY, maxX, maxY);
    }

    private static double InterfaceAngle(SupportPathSettings ps, int interfaceId) =>
        ps.Interlaced ? ps.InterfaceAngleDeg + ((interfaceId & 1) != 0 ? 45.0 : -45.0) : ps.ContactPattern == SupportFillPattern.Grid ? ps.BaseAngleDeg : ps.InterfaceAngleDeg;
}
