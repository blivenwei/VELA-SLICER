using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Support;

/// <summary>S6：一个复用组的出线（<see cref="SupportToolpaths"/>），逐块（一个多边形、一种用途）生成，按层并行。照原版不做悬空删除：出线结果原样交给后续的碰撞 / 跨实例 / 塔占地等检查。</summary>
internal static class SupportPathPass
{
    private static readonly (SupportAreaUse Use, bool Bridging)[] UseOrder = BuildUseOrder();

    private static (SupportAreaUse, bool)[] BuildUseOrder()
    {
        var order = new List<(SupportAreaUse, bool)>();
        foreach (SupportAreaUse u in SupportAssembly.Uses)
        {
            order.Add((u, false));
            order.Add((u, true));
        }

        return [.. order];
    }

    internal static List<SupportLayer> Run(IReadOnlyList<SupportLayer> layers, SupportPathSettings ps, ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(ps);
        ArgumentNullException.ThrowIfNull(parallel);
        CancellationToken ct = parallel.CancellationToken;
        var pool = new GeoWorkspacePool();

        // 交错写法的界面序号：逐个有界面（接触 / 界面 / 底部接触 / 过渡）的层递增（原版过渡层 base_interface 也计数〔Lix：SupportCommon.cpp〕）。
        var interfaceIds = new int[layers.Count];
        int id = 0;
        for (int k = 0; k < layers.Count; k++)
        {
            id += layers[k].SeedOnlyLayersBefore;
            bool any = layers[k].InterfaceSeed, raftContact = false;
            foreach (SupportArea a in layers[k].Areas)
            {
                any |= a.Use is SupportAreaUse.Interface or SupportAreaUse.BottomContact or SupportAreaUse.Transition;
                raftContact |= a.Raft == SupportRaftKind.Contact;
            }

            long? contactBottom = layers[k].ContactOnlyBottomNm;
            if (raftContact || contactBottom is not null)
            {
                // 只有接触的层（筏接触层、只有顶部接触的层）：序号取托住它的层（层顶 = 接触层底）的序号 + 1，没有托层取当前计数；均不递增计数〔Lix：SupportCommon.cpp〕。
                SupportLayer l = layers[k];
                long bottomZ = contactBottom ?? (l.PrintZNm - l.ThicknessNm);
                interfaceIds[k] = id;
                for (int j = k - 1; j >= 0; j--)
                {
                    if (Math.Abs(layers[j].PrintZNm - bottomZ) < 100)
                    {
                        interfaceIds[k] = interfaceIds[j] + 1;
                        break;
                    }
                }

                continue;
            }

            interfaceIds[k] = any ? id++ : id;
        }

        // 原版支撑层号（support_layer.id()）：非空支撑层的序号，从筏第 0 层起；只有种子而未输出的层原版照样建层，这里一并计入〔Lix 3bd21e04：SupportCommon.cpp〕。只供支撑熨烫的层间转角用。
        var layerIds = new int[layers.Count];
        for (int k = 0, lid = 0; k < layers.Count; k++)
        {
            lid += layers[k].SeedOnlyLayersBefore;
            layerIds[k] = lid++;
        }

        var output = new SupportLayer?[layers.Count];
        Parallel.For(0, layers.Count, parallel, k =>
        {
            SupportLayer l = layers[k];
            GeoWorkspace ws = pool.Rent();
            try
            {
                var areas = new List<SupportArea>();
                var units = new List<SupportPathUnit>();
                foreach ((SupportAreaUse u, bool bridging) in UseOrder)
                {
                    // 同一用途内按块的层厚升序（自由层高的合层；其余恒为 0，只有一组）；同层厚内再按筏类分组（有机树穿筏时筏基与同层树段同为基体，不得并成一块而丢掉筏类）。
                    var heights = new SortedSet<(long, SupportRaftKind)>();
                    foreach (SupportArea a in l.Areas)
                    {
                        if (a.Use == u && a.Bridging == bridging)
                        {
                            heights.Add((a.HeightNm, a.Raft));
                        }
                    }

                    foreach ((long h, SupportRaftKind kind) in heights)
                    {
                        var polys = new List<Polygon>();
                        FilamentId? f = null;
                        SupportRaftKind raft = SupportRaftKind.None;
                        bool up = false;
                        foreach (SupportArea a in l.Areas)
                        {
                            if (a.Use != u || a.Bridging != bridging || a.HeightNm != h || a.Raft != kind)
                            {
                                continue;
                            }

                            f = a.Filament;
                            raft = a.Raft;
                            up |= a.TransitionUp;
                            long height = h > 0 ? h : l.ThicknessNm;
                            int first = units.Count;
                            if (a.ContactLoops.Count > 0 || a.FillKeepout.Count > 0)
                            {
                                // 接触环：环先出，填充扣去扣除区；支撑岛仍为整块区域〔Lix 3bd21e04：SupportCommon.cpp〕。
                                int before = units.Count;
                                units.AddRange(SupportToolpaths.ContactLoopUnits(a.ContactLoops, a.Filament, l.ObjectLayer, height, ps));
                                PolygonSet fill = a.FillKeepout.Count > 0 ? new SupportGeo(ws, ct).Difference(a.Region, a.FillKeepout) : a.Region;
                                for (int i = 0; i < fill.Count; i++)
                                {
                                    units.AddRange(SupportToolpaths.Piece(
                                        fill[i], u, a.Filament, l.ObjectLayer, l.PrintZNm, height, interfaceIds[k], ps, ws, ct, bridging, a.Raft, a.TransitionUp));
                                }

                                if (units.Count > before)
                                {
                                    for (int i = 0; i < a.Region.Count; i++)
                                    {
                                        polys.Add(a.Region[i]);
                                    }
                                }

                                ModulateFrom(units, first, a, l.PrintZNm, ps, ws, ct);
                                continue;
                            }

                            for (int i = 0; i < a.Region.Count; i++)
                            {
                                List<SupportPathUnit> piece = SupportToolpaths.Piece(
                                    a.Region[i], u, a.Filament, l.ObjectLayer, l.PrintZNm, height, interfaceIds[k], ps, ws, ct, bridging, a.Raft, a.TransitionUp);
                                if (piece.Count > 0)
                                {
                                    polys.Add(a.Region[i]);
                                    units.AddRange(piece);
                                }
                            }

                            ModulateFrom(units, first, a, l.PrintZNm, ps, ws, ct);
                        }

                        if (polys.Count > 0)
                        {
                            areas.Add(new SupportArea(u, PolygonSet.Create(polys), f) { Bridging = bridging, HeightNm = h, Raft = raft, TransitionUp = up, OutsideIslands = ps.RaftOutsideIslands && raft is SupportRaftKind.FirstLayer or SupportRaftKind.Base or SupportRaftKind.Interface });
                        }
                    }
                }

                // Bambu 版中空树干里的闪电线：接在本层基体之后；首层（法兰）不出〔Bambu SupportCommon.cpp〕。
                if (l.BambuLightning.Count > 0 && l.PrintZNm - l.ThicknessNm > 0)
                {
                    units.AddRange(BambuLightningUnits(l, units, ps, ws, ct));
                }

                // 支撑熨烫：本层其余单元之后〔Lix 3bd21e04：SupportCommon.cpp，调高之后追加到 support_fills 末尾〕。
                if (ps.Ironing is not null && l.IronArea.Count > 0)
                {
                    units.AddRange(IroningUnits(layers, k, interfaceIds[k], layerIds[k], ps, ws, ct));
                }

                output[k] = areas.Count > 0 ? l with { Areas = areas, Units = units, BambuLightning = [] } : null;
            }
            finally
            {
                pool.Return(ws);
            }
        });

        var result = new List<SupportLayer>(layers.Count);
        foreach (SupportLayer? l in output)
        {
            if (l is not null)
            {
                result.Add(l);
            }
        }

        return result;
    }

    /// <summary>闪电线出线〔Bambu SupportCommon.cpp〕：线是在出线之前规划的，这里扣去本层基体护套中心线 ⊕ 0.85·w 与本层接触 / 界面 / 过渡 / 底部接触区 ⊕ 0.5·w，去掉短于 1 mm 的，
    /// 按基体流出开放线。本层没有基体时不出。</summary>
    private static List<SupportPathUnit> BambuLightningUnits(SupportLayer l, List<SupportPathUnit> units, SupportPathSettings ps, GeoWorkspace ws, CancellationToken ct)
    {
        Model.FilamentId? f = null;
        bool hasBase = false;
        var others = new List<PolygonSet>();
        foreach (SupportArea a in l.Areas)
        {
            if (a.Use == SupportAreaUse.Base)
            {
                hasBase = true;
                f = a.Filament;
            }
            else
            {
                others.Add(a.Region);
            }
        }

        if (!hasBase)
        {
            return [];
        }

        var g = new SupportGeo(ws, ct);
        long w = ps.LineWidthNm;
        BoundingBox2 box = BoundingBox2.Empty;
        foreach (Point2[] line in l.BambuLightning)
        {
            foreach (Point2 p in line)
            {
                box = box.Include(p);
            }
        }

        long sheathOffset = (long)(0.85 * w);
        BoundingBox2 near = Inflate(box, (long)(1.5 * sheathOffset) + 100);
        var blocked = new List<PolygonSet>();
        foreach (SupportPathUnit u in units)
        {
            if (u.Use != SupportAreaUse.Base)
            {
                continue;
            }

            foreach (Paths.ExtrusionPath p in u.Paths)
            {
                Point2[] pts = p.Points.ToArray();
                if (p.Closed && pts.Length > 0)
                {
                    pts = [.. pts, pts[0]];
                }

                if (pts.Length >= 2 && Meets(near, BoundingBox2.Of(pts)))
                {
                    blocked.Add(g.OffsetLine(pts, sheathOffset));
                }
            }
        }

        BoundingBox2 clipBox = Inflate(box, w);
        foreach (PolygonSet r in others)
        {
            if (r.Count > 0 && Meets(clipBox, TreeGeometry.Box(r)))
            {
                blocked.Add(g.Offset(r, w / 2, JoinKind.Miter, 3.0));
            }
        }

        List<Point2[]> lines = blocked.Count == 0 ? [.. l.BambuLightning] : g.Infill.ClipLinesOutside(l.BambuLightning, g.Union(blocked));
        var result = new List<SupportPathUnit>();
        foreach (Point2[] line in lines)
        {
            if (line.Length >= 2 && SupportToolpaths.Length(line, false) >= SupportAssembly.LightningMinLineNm)
            {
                result.Add(new SupportPathUnit(SupportUnitKind.OpenLine, SupportAreaUse.Base, f,
                    [SupportToolpaths.Path(line, false, w, l.ThicknessNm, ExtrusionRole.Support, false, ps, false)]));
            }
        }

        return result;
    }

    private static BoundingBox2 Inflate(BoundingBox2 b, long d) =>
        b.IsEmpty ? b : new BoundingBox2(new Point2(b.Min.X - d, b.Min.Y - d), new Point2(b.Max.X + d, b.Max.Y + d));

    private static bool Meets(BoundingBox2 a, BoundingBox2 b) =>
        !a.IsEmpty && !b.IsEmpty && a.Min.X <= b.Max.X && b.Min.X <= a.Max.X && a.Min.Y <= b.Max.Y && b.Min.Y <= a.Max.Y;

    private static void ModulateFrom(List<SupportPathUnit> units, int first, SupportArea a, long printZ, SupportPathSettings ps, GeoWorkspace ws, CancellationToken ct)
    {
        if (a.Overlaps.Count == 0 || units.Count == first)
        {
            return;
        }

        List<SupportPathUnit> mine = SupportToolpaths.Modulate(units.GetRange(first, units.Count - first), a.Overlaps, printZ, ps, ws, ct);
        units.RemoveRange(first, units.Count - first);
        units.AddRange(mine);
    }

    /// <summary>第 <paramref name="k"/> 层的熨烫单元：待熨烫区（<see cref="SupportLayer.IronArea"/>）先与本层界面区求交，下一支撑层的层底 ≤ 本层层顶 + ε（100 nm）
    /// 时扣去它的支撑岛（原版 support_islands）。耗材取本层界面块的耗材。</summary>
    private static List<SupportPathUnit> IroningUnits(IReadOnlyList<SupportLayer> layers, int k, int interfaceId, int layerId, SupportPathSettings ps, GeoWorkspace ws, CancellationToken ct)
    {
        SupportLayer l = layers[k];
        var g = new SupportGeo(ws, ct);
        var iface = new List<PolygonSet>();
        FilamentId? f = null;
        foreach (SupportArea a in l.Areas)
        {
            if (a.Use == SupportAreaUse.Interface)
            {
                iface.Add(a.Region);
                f = a.Filament;
            }
        }

        if (iface.Count == 0)
        {
            return [];
        }

        PolygonSet iron = g.Intersect(l.IronArea, iface.Count == 1 ? iface[0] : g.Union(iface));
        PolygonSet upper = PolygonSet.Empty;
        if (k + 1 < layers.Count && layers[k + 1] is { } u && u.PrintZNm - u.ThicknessNm <= l.PrintZNm + 100)
        {
            var parts = new List<PolygonSet>(u.Areas.Count);
            foreach (SupportArea a in u.Areas)
            {
                parts.Add(a.Region);
            }

            upper = parts.Count == 0 ? PolygonSet.Empty : g.Union(parts);
        }

        return SupportToolpaths.Ironing(iron, upper, f, l.ObjectLayer, interfaceId, layerId, ps, ws, ct);
    }
}
