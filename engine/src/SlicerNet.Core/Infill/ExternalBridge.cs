using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 外部桥接面，照原版行为：〔Lix 3bd21e04 `PrintObject.cpp` `detect_surfaces_type`（悬空底面 = 区域 − 下一层，开运算 w_ext/10）；
/// `LayerRegion.cpp` `process_external_surfaces`；`Algorithm/RegionExpansion.cpp`（波前：首步外扩后裁回、之后每步外扩再裁回）；
/// `BridgeDetector.hpp`、`PrincipalComponents2D.cpp`（桥向：浮边代价最小，无浮边取第二主成分）〕。
/// 差异：几何核与弧容差、波前种子写法、候选遍历次序、binary64。
/// </summary>
internal static class ExternalBridge
{
    /// <summary>一块桥接面与它的桥线方向（度，线的走向）。</summary>
    internal readonly record struct Surface(PolygonSet Area, double AngleDeg);

    /// <summary>原版每步外扩 0.1 mm、至多 5 步〔`process_external_surfaces`〕。</summary>
    private const long ExpansionStepNm = 100_000;

    private const int MaxExpansionSteps = 5;

    /// <summary>
    /// 求本区域本层的外部桥接面，并从各角色中扣除。<paramref name="fillArea"/> 为本区域的填充区（原版的 fill_surfaces 范围），
    /// <paramref name="roles"/> 为已划分的角色（底面 = 下一层没有材料托住的部分）。返回改后的角色（含桥接面列表）。
    /// </summary>
    internal static RolePartition Apply(InfillGeometry geo, RolePartition roles, PolygonSet fillArea, in InfillParameters p, PolygonSet supported)
    {
        // 界面壳托底〔2.5.2 `LayerRegion.cpp`：先按桥处理 stBottomBridge，再把 stBottom 按底面扩张〕：托底不进桥，桥处理之后（扣去桥面）并回底面、做底面扩张。
        // 底面完全支撑时全部底面本来就按底面扩张，不必分开。
        supported = supported.Count == 0 || roles.Bottom.Count == 0 || p.BottomFullySupported || p.LayerIndex < 1 ? PolygonSet.Empty : geo.Inter(supported, roles.Bottom);
        if (supported.Count == 0)
        {
            return Apply(geo, roles, fillArea, p);
        }

        RolePartition bridged = Apply(geo, roles with { Bottom = geo.Diff(roles.Bottom, supported) }, fillArea, p);
        var cut = new List<PolygonSet>(bridged.ExternalBridges.Count);
        foreach (Surface b in bridged.ExternalBridges)
        {
            cut.Add(b.Area);
        }

        PolygonSet kept = cut.Count == 0 ? supported : geo.Diff(supported, geo.Union(cut));
        RolePartition merged = bridged with { Bottom = geo.Union([bridged.Bottom, kept]) };
        PolygonSet sources = geo.Inter(kept, fillArea);
        return sources.Count == 0 ? merged : SurfaceExpansion.ExpandBottom(geo, merged, sources, fillArea, p);
    }

    internal static RolePartition Apply(InfillGeometry geo, RolePartition roles, PolygonSet fillArea, in InfillParameters p)
    {
        if (p.LayerIndex < 1 || roles.Bottom.Count == 0 || fillArea.Count == 0)
        {
            return roles;
        }

        // 1. 悬空底面 = 底面 ∩ 填充区〔Lix LayerRegion.cpp slices_to_fill_surfaces_clipped〕。开运算（w_ext/10，miter）已在角色划分里做过，
        // 此处不再二次开运算（round 开运算会把桥块直角磨圆，圆角弧落在锚外成了浮边，桥向误判）。
        PolygonSet bridges = geo.Inter(roles.Bottom, fillArea);
        if (bridges.Count == 0)
        {
            return roles;
        }

        // 底面完全支撑（零间隙的自动支撑）时悬空底面记底面不记桥，改做底面扩张〔Lix 3bd21e04 `PrintObject.cpp` bottom_is_fully_supported〕。
        if (p.BottomFullySupported)
        {
            return SurfaceExpansion.ExpandBottom(geo, roles, bridges, fillArea, p);
        }

        (long eSolid, long eMin, long closing) = Expansions(p);
        var zones = new (PolygonSet Area, long Expansion)[]
        {
            (geo.Inter(geo.Union([roles.Solid, roles.Bridge]), fillArea), eSolid),
            (geo.Inter(roles.Sparse, fillArea), eMin),
            (geo.Inter(roles.Top, fillArea), eSolid),
        };

        // 3. 每个桥块对每个扩张区连通块做波前扩张；记下种子落入的连通块（桥向的锚）。
        int nb = bridges.Count;
        var expansions = new List<(int Bridge, int Zone, int Component, PolygonSet Area)>();
        var anchors = new List<PolygonSet>[nb];
        for (int b = 0; b < nb; b++)
        {
            anchors[b] = [];
        }

        for (int z = 0; z < zones.Length; z++)
        {
            PolygonSet zone = zones[z].Area;
            for (int c = 0; c < zone.Count; c++)
            {
                PolygonSet comp = PolygonSet.Create([zone[c]]);
                for (int b = 0; b < nb; b++)
                {
                    if (Wave(geo, PolygonSet.Create([bridges[b]]), comp, zones[z].Expansion) is not { } wave)
                    {
                        continue; // 种子不落入此连通块
                    }

                    anchors[b].Add(comp);
                    if (wave.Count > 0)
                    {
                        expansions.Add((b, z, c, wave));
                    }
                }
            }
        }

        // 4. 桥向（每块）。
        var angle = new double[nb];
        for (int b = 0; b < nb; b++)
        {
            // 固定桥角取键值；否则自动方向，相对时再加键值〔Lix LayerRegion.cpp〕。固定桥角照原版加按模型对齐的实例旋转；相对、自动不加。
            angle[b] = p.FixedBridgeAngle ? p.BridgeAngleDeg + p.AlignOffsetDegExact
                : Direction(geo, bridges[b], anchors[b]) + (p.BridgeAngleDeg > 0 ? p.BridgeAngleDeg : 0);
        }

        // 5. 分组：同一扩张区连通块内扩张相交的桥块归为一组（取小号为组首）；组内合并、闭运算。
        var parent = new int[nb];
        for (int b = 0; b < nb; b++)
        {
            parent[b] = b;
        }

        int Find(int x)
        {
            while (parent[x] != x)
            {
                x = parent[x];
            }

            return x;
        }

        if (!p.FixedBridgeAngle)
        {
            for (int i = 0; i < expansions.Count; i++)
            {
                for (int j = i + 1; j < expansions.Count; j++)
                {
                    if (expansions[i].Bridge != expansions[j].Bridge && expansions[i].Zone == expansions[j].Zone && expansions[i].Component == expansions[j].Component
                        && geo.Inter(expansions[i].Area, expansions[j].Area).Count > 0)
                    {
                        int a = Find(expansions[i].Bridge), c = Find(expansions[j].Bridge);
                        if (a < c)
                        {
                            parent[c] = a;
                        }
                        else if (c < a)
                        {
                            parent[a] = c;
                        }
                    }
                }
            }
        }
        else
        {
            for (int b = 1; b < nb; b++)
            {
                parent[b] = 0;
            }
        }

        var surfaces = new List<Surface>();
        var all = new List<PolygonSet>();
        for (int head = 0; head < nb; head++)
        {
            if (Find(head) != head)
            {
                continue;
            }

            var acc = new List<PolygonSet>();
            for (int b = head; b < nb; b++)
            {
                if (Find(b) == head)
                {
                    acc.Add(PolygonSet.Create([bridges[b]]));
                    foreach ((int eb, int _, int _, PolygonSet area) in expansions)
                    {
                        if (eb == b)
                        {
                            acc.Add(area);
                        }
                    }
                }
            }

            PolygonSet merged = geo.Union(acc);
            PolygonSet closed = closing > 0 ? geo.OffsetMiter(geo.OffsetMiter(merged, closing), -closing) : merged; // 原版 closing_ex 缺省 miter、斜接限 3〔Lix `LayerRegion.cpp`、`ClipperUtils.hpp`〕
            if (closed.Count > 0)
            {
                surfaces.Add(new Surface(closed, angle[head]));
                all.Add(closed);
            }
        }

        if (surfaces.Count == 0)
        {
            return roles;
        }

        PolygonSet cut = geo.Union(all);
        return new RolePartition(geo.Diff(roles.Bottom, cut), geo.Diff(roles.Top, cut), geo.Diff(roles.Bridge, cut), geo.Diff(roles.Solid, cut), geo.Diff(roles.Sparse, cut))
        {
            ExternalBridges = surfaces,
        };
    }

    private const long ScaledEpsilonNm = 100;

    /// <summary>
    /// 外部面的扩张量〔Lix `LayerRegion.cpp` `process_external_surfaces`〕：向内部实心（与顶面）扩张 √2·W_sh，W_sh = ½ w_ext + s_ext + (N − 1)·s_in；
    /// 向稀疏扩张 s_in；N = 0 时 W_sh 与向稀疏的扩张量都取原版 SCALED_EPSILON = 100 nm。闭运算半径 0.55·0.65·1.05·s_sol。
    /// </summary>
    internal static (long Solid, long Sparse, long Closing) Expansions(in InfillParameters p)
    {
        long sExt = InfillSpacing.LineSpacingNm(p.OuterWallWidthNm, p.LayerHeightNm);
        long sIn = InfillSpacing.LineSpacingNm(p.InnerWallWidthNm, p.LayerHeightNm);
        long shell = p.WallLoops > 0 ? (p.OuterWallWidthNm / 2) + sExt + (sIn * (p.WallLoops - 1)) : ScaledEpsilonNm;
        long eMin = p.WallLoops > 0 ? sIn : ScaledEpsilonNm;
        long eSolid = (long)Math.Floor((shell * Math.Sqrt(2.0)) + 0.5);
        long sSol = InfillSpacing.LineSpacingNm(p.SolidWidthNm, p.LayerHeightNm);
        long closing = (long)Math.Floor((0.55 * 0.65 * 1.05 * sSol) + 0.5);
        return (eSolid, eMin, closing);
    }

    /// <summary>
    /// <paramref name="src"/> 向扩张区的一个连通块 <paramref name="comp"/> 做波前扩张（上限 <paramref name="expansion"/>），照原版 Clipper1 写法
    /// 〔Lix 3bd21e04 `Algorithm/RegionExpansion.cpp`：种子外扩（jtSquare）、`wave_seeds`、`propagate_wave_from_boundary`（首步 jtRound 外扩，之后每步逐环
    /// jtRound 外扩并与连通块求交；
    /// 弧容差 0.1 mm、最短边 = 首步 × 0.005，库再把弧容差限到 |δ|/4）〕。种子为空（不接触该连通块）时返回 null；否则返回扩张所得（可能为空）。
    /// </summary>
    internal static PolygonSet? Wave(InfillGeometry geo, PolygonSet src, PolygonSet comp, long expansion)
    {
        _ = geo;
        Steps st = Steps.Build(expansion);

        // 种子是源块外扩 tiny 后裁入连通块所得：两者包围盒相距超过 2·tiny 时种子必为空，直接返回（结果相同）。
        // 逐对调用，多彩模型两边各有数千块，绝大多数对相距很远。
        long reach = (long)Math.Ceiling(2.0 * st.Tiny) + 2;
        BoundingBox2 sb = InfillGeometry.Box(src), cb = InfillGeometry.Box(comp);
        if (sb.IsEmpty || cb.IsEmpty || sb.Max.X + reach < cb.Min.X || cb.Max.X + reach < sb.Min.X || sb.Max.Y + reach < cb.Min.Y || cb.Max.Y + reach < sb.Min.Y)
        {
            return null;
        }

        List<List<C1.IntPoint>> boundary = Clipper1Ops.ToPaths(comp);
        List<List<C1.IntPoint>> seeds = Seeds(src, boundary, st.Tiny);
        if (seeds.Count == 0)
        {
            return null;
        }

        var initial = new List<List<C1.IntPoint>>();
        foreach (List<C1.IntPoint> seed in seeds)
        {
            C1.EndType end = seed[0] == seed[^1] ? C1.EndType.etClosedLine : C1.EndType.etOpenRound;
            initial.AddRange(WaveOffset([seed], st.Initial, st.Initial, end));
        }

        // 波前裁剪用按种子包围盒外扩 max_inflation 裁过的连通块〔Lix `RegionExpansion.cpp`：max_inflation = (tiny + 步数·首步)·1.1〕：
        // 波前到不了盒外，大连通块（多彩模型一块可有上万顶点）不必每步整块参与。
        float maxInflation = (st.Tiny + ((st.Others + 1) * st.Initial)) * 1.1f;
        List<List<C1.IntPoint>> clipping = ClipToBox(boundary, PathsBox(seeds), (long)maxInflation);
        List<List<C1.IntPoint>> wave = WaveClip(initial, clipping);
        for (int k = 0; k < st.Others; k++)
        {
            wave = WaveClip(WaveOffset(wave, st.Initial, st.Initial, C1.EndType.etClosedPolygon), clipping);
        }

        return Clipper1Ops.FromPaths(wave);
    }

    /// <summary>原版 wave_seeds（单个源块对单个连通块）：源块各环 jtSquare 外扩 tiny（孔按 −tiny），首点接到末尾当开折线，与连通块求交（NonZero），再接回起点处断开的两段。</summary>
    private static List<List<C1.IntPoint>> Seeds(PolygonSet src, List<List<C1.IntPoint>> boundary, float tiny)
    {
        var zsrc = new List<List<C1.IntPoint>>();
        foreach (List<C1.IntPoint> ring in Clipper1Ops.ToPaths(src))
        {
            // 原版 Execute 前把环转正、外环 +tiny、孔 −tiny；与 RawOffset 的"逆时针用原量、顺时针用相反量"同一结果。
            foreach (List<C1.IntPoint> e in Clipper1Ops.RawOffset([ring], tiny, C1.JoinType.jtSquare, Clipper1Ops.DefaultMiterLimit))
            {
                if (e.Count >= 2)
                {
                    e.Add(e[0]);
                    zsrc.Add(e);
                }
            }
        }

        if (zsrc.Count == 0 || boundary.Count == 0)
        {
            return [];
        }

        // 连通块先裁到种子开折线的包围盒（盒内区域不变）：原版一次对全部源块与连通块求交，这里逐对求，不裁时每对都整块加入大连通块。
        var c = new C1.Clipper();
        c.AddPaths(ClipToBox(boundary, PathsBox(zsrc), 0), C1.PolyType.ptClip, true);
        foreach (List<C1.IntPoint> z in zsrc)
        {
            c.AddPath(z, C1.PolyType.ptSubject, false);
        }

        var tree = new C1.PolyTree();
        c.Execute(C1.ClipType.ctIntersection, tree, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero);
        List<List<C1.IntPoint>> segments = C1.Clipper.PolyTreeToPaths(tree);
        segments.RemoveAll(static q => q.Count < 2);
        MergeSplits(segments, zsrc);
        return segments;
    }

    private static void MergeSplits(List<List<C1.IntPoint>> paths, List<List<C1.IntPoint>> zsrc)
    {
        var splits = new Dictionary<(long X, long Y), int>();
        foreach (List<C1.IntPoint> z in zsrc)
        {
            splits.TryAdd((z[0].X, z[0].Y), -1);
        }

        for (int i = 0; i < paths.Count;)
        {
            List<C1.IntPoint> path = paths[i];
            bool merged = false;
            C1.IntPoint front = path[0], back = path[^1];
            if (front != back)
            {
                bool endFront = true;
                C1.IntPoint key = front;
                if (!splits.ContainsKey((front.X, front.Y)))
                {
                    endFront = false;
                    key = back;
                }

                if (splits.TryGetValue((key.X, key.Y), out int other))
                {
                    if (other == -1)
                    {
                        splits[(key.X, key.Y)] = i;
                    }
                    else
                    {
                        List<C1.IntPoint> o = paths[other];
                        PolylinesMerge(o, o[0] == key, path, endFront);
                        if (i == paths.Count - 1)
                        {
                            paths.RemoveAt(i);
                            break;
                        }

                        paths[i] = paths[^1];
                        paths.RemoveAt(paths.Count - 1);
                        merged = true;
                    }
                }
            }

            if (!merged)
            {
                i++;
            }
        }
    }

    private static void PolylinesMerge(List<C1.IntPoint> dst, bool dstAtFront, List<C1.IntPoint> src, bool srcAtFront)
    {
        if (dstAtFront)
        {
            dst.Reverse();
        }

        if (!srcAtFront)
        {
            src.Reverse();
        }

        dst.AddRange(src.GetRange(1, src.Count - 1));
        if (dstAtFront)
        {
            dst.Reverse();
        }
    }

    /// <summary>波前外扩：jtRound、弧容差 0.1 mm、最短边 = 首步 × 0.005；闭合多边形逐环按方向取号（原版 wavefront_step）。</summary>
    private static List<List<C1.IntPoint>> WaveOffset(List<List<C1.IntPoint>> paths, float delta, float initialStep, C1.EndType end)
    {
        var result = new List<List<C1.IntPoint>>();
        var piece = new List<List<C1.IntPoint>>();
        foreach (List<C1.IntPoint> path in paths)
        {
            var co = new C1.ClipperOffset { ArcTolerance = WaveArcToleranceNm, ShortestEdgeLength = initialStep * ShortestEdgeFactor };
            co.AddPath(path, C1.JoinType.jtRound, end);
            bool ccw = end != C1.EndType.etClosedPolygon || C1.Clipper.Orientation(path);
            piece.Clear();
            co.Execute(ref piece, ccw ? delta : -delta);
            foreach (List<C1.IntPoint> q in piece)
            {
                if (!ccw)
                {
                    q.Reverse();
                }

                result.Add(q);
            }
        }

        return result;
    }

    /// <summary>原版 wavefront_clip：与连通块求交，主体与裁剪体都按 pftPositive。</summary>
    /// <summary>各路径点的包围盒 (minX, minY, maxX, maxY)。</summary>
    private static (long X0, long Y0, long X1, long Y1) PathsBox(List<List<C1.IntPoint>> paths)
    {
        long x0 = long.MaxValue, y0 = long.MaxValue, x1 = long.MinValue, y1 = long.MinValue;
        foreach (List<C1.IntPoint> path in paths)
        {
            foreach (C1.IntPoint q in path)
            {
                x0 = Math.Min(x0, q.X);
                y0 = Math.Min(y0, q.Y);
                x1 = Math.Max(x1, q.X);
                y1 = Math.Max(y1, q.Y);
            }
        }

        return (x0, y0, x1, y1);
    }

    /// <summary>
    /// 原版 clip_clipper_polygon_with_subject_bbox〔Lix 3bd21e04 `ClipperUtils.cpp`〕：逐环删去"本点与前后两点（前点为上一个保留点）都在盒外同一侧"的点，
    /// 替代的弦也在该侧盒外，与盒相交的边原样保留，盒内的环绕数不变；空环丢弃。盒为 <paramref name="box"/> 各边外扩 <paramref name="inflate"/>。
    /// </summary>
    private static List<List<C1.IntPoint>> ClipToBox(List<List<C1.IntPoint>> src, (long X0, long Y0, long X1, long Y1) box, long inflate)
    {
        long x0 = box.X0 - inflate, y0 = box.Y0 - inflate, x1 = box.X1 + inflate, y1 = box.Y1 + inflate;
        int Sides(C1.IntPoint q) => (q.X < x0 ? 1 : 0) | (q.X > x1 ? 2 : 0) | (q.Y < y0 ? 8 : 0) | (q.Y > y1 ? 4 : 0);
        var result = new List<List<C1.IntPoint>>(src.Count);
        foreach (List<C1.IntPoint> ring in src)
        {
            int cnt = ring.Count;
            if (cnt < 3)
            {
                continue;
            }

            var kept = new List<C1.IntPoint>();
            int sidesPrev = Sides(ring[cnt - 1]);
            int sidesThis = Sides(ring[0]);
            for (int i = 0; i < cnt - 1; i++)
            {
                int sidesNext = Sides(ring[i + 1]);
                if (sidesThis == 0 || (sidesPrev & sidesThis & sidesNext) == 0)
                {
                    kept.Add(ring[i]);
                    sidesPrev = sidesThis;
                }

                sidesThis = sidesNext;
            }

            if (kept.Count == 0)
            {
                continue;
            }

            if (sidesThis == 0 || (sidesPrev & sidesThis & Sides(kept[0])) == 0)
            {
                kept.Add(ring[cnt - 1]);
            }

            result.Add(kept);
        }

        return result;
    }

    private static List<List<C1.IntPoint>> WaveClip(List<List<C1.IntPoint>> wave, List<List<C1.IntPoint>> boundary)
    {
        var c = new C1.Clipper();
        c.AddPaths(wave, C1.PolyType.ptSubject, true);
        c.AddPaths(boundary, C1.PolyType.ptClip, true);
        var output = new List<List<C1.IntPoint>>();
        c.Execute(C1.ClipType.ctIntersection, output, C1.PolyFillType.pftPositive, C1.PolyFillType.pftPositive);
        return output;
    }

    private const double WaveArcToleranceNm = 100_000;

    private const double ShortestEdgeFactor = 0.005;

    /// <summary>
    /// 桥向（度，线的走向）〔BridgeDetector.hpp〕：浮边 = 桥块轮廓 − (锚 ⊕ ε) 的各段；没有浮边取面积的第二主成分；否则对各浮边法向
    /// （按 ⌈atan2·1000⌉ 去重）求代价 Σ|浮边 · 法向|，取最小者的垂直方向。返回完整角 180° + atan2(d)，值域 [0°, 360°]〔Lix LayerRegion.cpp〕。
    /// 例外：最小代价不唯一时，原版取 unordered_map 遍历中的先到者，其次序取决于 Clipper 输出次序与标准库散列表，我方无对应，
    /// 仍取有序表中的先到者并按 180° 取模（已知差异）。
    /// </summary>
    internal static double Direction(InfillGeometry geo, Polygon bridge, List<PolygonSet> anchors)
    {
        var lines = new List<(Point2 A, Point2 B)>();
        PolygonSet anchor = geo.OffsetMiter(geo.Union(anchors), ScaledEpsilonNm); // expand(anchor_areas, SCALED_EPSILON)，原版默认 miter
        var grid = new Walls.EdgeTree(anchor);
        foreach (Point2[] ring in bridge.Rings())
        {
            for (int i = 0; i < ring.Length; i++)
            {
                Point2 a = ring[i], b = ring[(i + 1) % ring.Length];
                List<double> ts = grid.IsEmpty ? [] : grid.Crossings(a, b);
                StableSort.Sort(ts);
                double prev = 0;
                ts.Add(1);
                foreach (double t in ts)
                {
                    double mt = 0.5 * (prev + t);
                    double mx = a.X + (mt * (b.X - a.X)), my = a.Y + (mt * (b.Y - a.Y));
                    if (t > prev && (grid.IsEmpty || !grid.Contains(mx, my)))
                    {
                        lines.Add((Lerp(a, b, prev), Lerp(a, b, t)));
                    }

                    prev = t;
                }
            }
        }

        double dx, dy;
        bool tie = false;
        if (lines.Count == 0)
        {
            (dx, dy) = SecondPrincipalComponent(bridge);
        }
        else
        {
            var normals = new SortedDictionary<double, (double X, double Y)>();
            foreach ((Point2 a, Point2 b) in lines)
            {
                double nx = b.Y - (double)a.Y, ny = -(b.X - (double)a.X); // 原版 Line::normal()
                double len = Math.Sqrt((nx * nx) + (ny * ny));
                if (len == 0)
                {
                    continue;
                }

                nx /= len;
                ny /= len;
                double key = Math.Ceiling(Math.Atan2(ny, nx) * 1000.0);
                normals.TryAdd(key, (nx, ny));
            }

            (double X, double Y) best = (1, 1);
            double min = double.MaxValue;
            foreach ((double X, double Y) n in normals.Values)
            {
                double cost = 0;
                foreach ((Point2 a, Point2 b) in lines)
                {
                    cost += Math.Abs(((b.X - (double)a.X) * n.X) + ((b.Y - (double)a.Y) * n.Y));
                }

                if (cost < min)
                {
                    min = cost;
                    best = (n.Y, -n.X);
                    tie = false;
                }
                else if (cost == min)
                {
                    tie = true;
                }
            }

            (dx, dy) = best;
        }

        double deg = Math.Atan2(dy, dx) * 180.0 / Math.PI;
        return tie ? ((deg % 180.0) + 180.0) % 180.0 : 180.0 + deg;
    }

    /// <summary>面积二阶矩的第二主成分方向（单位向量；面积 ≤ 0 时 (1, 0)）〔PrincipalComponents2D.cpp；返回 pc2〕。</summary>
    private static (double X, double Y) SecondPrincipalComponent(Polygon poly)
    {
        double area = 0, cx = 0, cy = 0, sxx = 0, syy = 0, sxy = 0;
        foreach (Point2[] ring in poly.Rings())
        {
            if (ring.Length < 3)
            {
                continue;
            }

            double x0 = ring[0].X / 1e6, y0 = ring[0].Y / 1e6;
            for (int i = 2; i < ring.Length; i++)
            {
                double x1 = ring[i - 1].X / 1e6, y1 = ring[i - 1].Y / 1e6, x2 = ring[i].X / 1e6, y2 = ring[i].Y / 1e6;
                double sign = (((x1 - x0) * (y2 - y1)) - ((y1 - y0) * (x2 - x1))) > 0 ? 1 : -1;
                double j = Math.Abs(((x1 - x0) * (y2 - y0)) - ((x2 - x0) * (y1 - y0)));
                area += sign * j * 0.5;
                cx += sign * j * (x0 + x1 + x2) / 6.0;
                cy += sign * j * (y0 + y1 + y2) / 6.0;
                sxx += sign * j * ((x0 * x0) + (x1 * x1) + (x1 * x2) + (x2 * x2) + (x0 * (x1 + x2))) / 12.0;
                syy += sign * j * ((y0 * y0) + (y1 * y1) + (y1 * y2) + (y2 * y2) + (y0 * (y1 + y2))) / 12.0;
                sxy += sign * j * ((y0 * (x1 + x2)) + (x0 * ((2 * y0) + y1 + y2)) + (y1 * x2) + (x1 * y2) + (2 * x1 * y1) + (2 * x2 * y2)) / 24.0;
            }
        }

        if (area <= 0)
        {
            return (1, 0);
        }

        double mx = cx / area, my = cy / area;
        double vx = (sxx / area) - (mx * mx), vy = (syy / area) - (my * my);
        double cov = (sxy / area) - (mx * my);
        (double X, double Y) pc2;
        if (Math.Abs(cov) < 1e-4)
        {
            pc2 = vy > vx ? (vx, 0) : (0, vy);
        }
        else
        {
            double root = Math.Sqrt(((vx - vy) * (vx - vy)) + (4 * cov * cov));
            double ea = 0.5 * (vx + vy + root), eb = 0.5 * (vx + vy - root);
            (double, double) va = ((ea - vy) / cov, 1), vb = ((eb - vy) / cov, 1);
            pc2 = ea > eb ? vb : va;
        }

        double len = Math.Sqrt((pc2.X * pc2.X) + (pc2.Y * pc2.Y));
        return len == 0 ? (1, 0) : (pc2.X / len, pc2.Y / len);
    }

    private static Point2 Lerp(Point2 a, Point2 b, double t) =>
        new((long)Math.Floor(a.X + (t * (b.X - a.X)) + 0.5), (long)Math.Floor(a.Y + (t * (b.Y - a.Y)) + 0.5));

    /// <summary>原版 RegionExpansionParameters::build（float 运算）。</summary>
    private readonly record struct Steps(float Tiny, float Initial, int Others)
    {
        internal static Steps Build(long full)
        {
            float f = Math.Max(1, full);
            float tiny = Math.Min(0.25f * f, 50_000f);
            int n = (int)Math.Ceiling((f - tiny) / (float)ExpansionStepNm);
            n = Math.Max(1, Math.Min(n, MaxExpansionSteps));
            float initial = (f - tiny) / n;
            if (n > 1 && 0.25 * initial < tiny)
            {
                n = Math.Max(1, (int)Math.Floor((f - tiny) / (4.0 * tiny)));
                initial = (f - tiny) / n;
            }

            if (0.25 * initial < tiny || n == 1)
            {
                tiny = 0.2f * f;
                initial = 0.8f * f;
            }

            return new Steps(tiny, initial, n - 1);
        }
    }
}
