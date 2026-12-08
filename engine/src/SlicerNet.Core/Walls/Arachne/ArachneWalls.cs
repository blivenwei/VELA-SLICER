using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region;
using SlicerNet.Core.Geo.SegmentVoronoi;
using SlicerNet.Core.Model;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.Walls.Arachne;

/// <summary>
/// <c>wall_generator</c> = arachne 的一个区域的墙，照参照实现自行实现〔Lix `PerimeterGenerator.cpp` process_arachne、traverse_extrusions〕：
/// 逐岛：岛按 resolution 简化后内缩 (w₁ − s₁)/2（精确外墙为 w₁ − s₁）得 last，按墙圈数出变线宽墙，顶面单墙照原版两遍；
/// 墙线次序：加相邻圈的先后约束，从首条墙线首点起贪心取最近的可打墙线；墙线转路径：detect_overhang_wall 时在下一层 ⊕ n/2 的边界处切开，各段按线宽差 0.05 mm 拆成定宽路径；
/// 填充区：墙内轮廓按 resolution 简化，(· ⊖ m/2) ⊕ (inset + m/2)，并上顶面区 ⊕ top_inset。
/// </summary>
internal static class ArachneWalls
{
    private const double OneMinusQuarterPi = 1.0 - (0.25 * Math.PI);

    /// <summary>原版 Flow 的线宽 / 线距：单精度 mm 换算为 nm（scale_ 后向零截断）。</summary>
    private static long ScaleF(float mm) => (long)((double)mm / 1e-6);

    private static float WidthF(long nm) => (float)(nm * 1e-6);

    private static float SpacingF(float width, float height) => width - (height * (float)OneMinusQuarterPi);

    internal static RegionWalls Compute(PolygonSet r, PolygonSet rUncomp, in AdjacentLayers window, in WallParameters p, GeoWorkspace? ws, CancellationToken ct)
    {
        ArachneSettings a = p.Arachne!;
        var ro = new RegionOptions { AssumeCanonical = true, Workspace = ws, CancellationToken = ct };
        var oo = new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = ro }; // 偏置的输入都是规范集
        float hF = (float)(p.LayerHeightNm * 1e-6);
        float extWF = WidthF(p.OuterWidthNm), innerWF = WidthF(p.InnerWidthNm);
        float extSF = SpacingF(extWF, hF), innerSF = SpacingF(innerWF, hF);
        long extWidth = ScaleF(extWF), extSpacing = ScaleF(extSF), perimeterSpacing = ScaleF(innerSF), perimeterWidth = ScaleF(innerWF);
        long extSpacing2 = WallToolPaths.ScaledF(0.5f * (extSF + innerSF));
        bool firstLayer = p.PrintFirstLayer; // 打印首层：外墙先后〔Lix PerimeterGenerator.cpp layer_id == 0〕
        float solidWF = WidthF(a.SolidWidthNm); // 首层时 P5 读入的即各头的首层线宽
        float sparseWF = WidthF(a.SparseWidthNm);
        long solidSpacing = ScaleF(SpacingF(solidWF, hF));
        long halfInfillBead = Math.Max(ScaleF(sparseWF), ScaleF(solidWF)) / 2;
        long scaledResolution = Math.Max(p.ResolutionNm, 100);
        long surfaceResolution = (long)p.GapSimplifyNm;
        bool topmost = window.UpperUnion.Count == 0 && !window.HasUpperLayer; // 原版 is_topmost_layer = upper_slices == nullptr
        bool bottom = p.LayerIndex == 0; // 物体首层〔Lix PerimeterGenerator.cpp layer_id == raft_layers〕
        bool oneWallTop = p.OnlyOneWallTop && p.TopShellLayers > 0;
        bool preciseOuter = p.PreciseOuterWall;
        long wall0Inset = preciseOuter ? -(extWidth / 2 - extSpacing / 2) : 0;
        ArachneParams prm = a.ToParams(topmost || bottom) with { FrameOrigin = p.FrameOrigin };
        // 首层外侧 brim 时外墙先〔2.5.2 `PerimeterGenerator.cpp` outer_walls_first_for_brim〕。
        bool outerFirst = a.RawSequence == WallSequenceMode.OuterInner || (a.RawSequence == WallSequenceMode.InnerOuterInner && !firstLayer)
            || (firstLayer && p.BrimOuterWallsFirst);

        // 沉孔搭桥〔2.5.2 process_no_bridge，与 classic 同一实现〕：出墙前改写各面，挖出部分按原岛交 P6；改写后的面按与原岛的交叠归岛。
        PolygonSet surfaces = r;
        int[]? surfaceIsland = null;
        PolygonSet[]? counterboreFill = null;
        if (p.Counterbore != CounterboreMode.None && window.LowerXy.Count > 0 && r.Count > 0)
        {
            CounterboreBridging.Result cb = CounterboreBridging.Apply(r, window.LowerXy, p, ws, ct);
            if (cb.Changed)
            {
                surfaces = cb.Surface;
                counterboreFill = cb.Fill;
                var boxes = new BoundingBox2[r.Count];
                for (int b = 0; b < r.Count; b++)
                {
                    boxes[b] = BoundingBox2.Of(r[b].Outer);
                }

                surfaceIsland = WallGenerator.SurfaceIslands(surfaces, r, boxes, ro);
            }
        }

        bool extraOn = p.ExtraOverhangPerimeters && p.DetectOverhang && p.OverhangSpacingNm > 0 && p.WallLoopsSetting > 0 && window.OverhangLimit is not null && window.OverhangLimitSet is not null;
        var extras = new List<WallOverhangPerimeter>();
        var surfaceWalls = new List<IslandWalls>(surfaces.Count);

        var loops = new List<WallLoop>();
        UnsupportedWalls.Geometry? deferPre = p.UnsupportedLast ? new UnsupportedWalls.Geometry() : null;
        var lines = new List<WallLine>();
        var order = new List<int>();
        var islands = new IslandWalls[r.Count];
        for (int si = 0; si < surfaces.Count; si++)
        {
            ct.ThrowIfCancellationRequested();
            int i = surfaceIsland is null ? si : surfaceIsland[si];
            PolygonSet surface = PolygonSet.Create([surfaces[si]]);
            int loopNumber = p.Loops - 1;
            if (bottom && p.OneWallFirstLayer)
            {
                loopNumber = 0;
            }

            if (topmost && loopNumber > 0 && oneWallTop)
            {
                loopNumber = 0;
            }

            PolygonSet simplified = WallGenerator.SimplifiedRegion(surface, surfaceResolution, ro, ct);
            long lastDelta = preciseOuter ? extWidth - extSpacing : MedialAxisGeometry.RoundHalfAway((extWidth / 2.0) - (extSpacing / 2.0));
            PolygonSet last = RegionOps.Offset(RingInput.FromSet(simplified), -lastDelta, oo);
            int innerLoopNumber = oneWallTop && !topmost ? loopNumber - 1 : -1;
            if (oneWallTop && loopNumber > 0)
            {
                loopNumber = 0;
            }

            var wtp = new WallToolPaths(last, extSpacing, perimeterSpacing, loopNumber + 1, wall0Inset, p.LayerHeightNm, prm, ro);
            List<List<ExtrusionLine>> perimeters = wtp.GetToolPaths();
            PolygonSet infillContour = wtp.GetInnerContour();
            PolygonSet top = PolygonSet.Empty;
            if (innerLoopNumber >= 0)
            {
                top = infillContour.Count == 0 ? PolygonSet.Empty
                    : RegionOps.Difference(RingInput.FromSet(infillContour), FillRule.NonZero, RingInput.FromSet(window.UpperUnion), FillRule.NonZero, ro);
                if (top.Count > 0)
                {
                    if (window.LowerCompensated is { } lower)
                    {
                        long bridgeOffset = Math.Max(extSpacing, perimeterWidth);
                        PolygonSet overBridge = RegionOps.Difference(RingInput.FromSet(top), FillRule.NonZero, RingInput.FromSet(lower), FillRule.NonZero, ro);
                        PolygonSet bridges = RegionOps.Offset(RingInput.FromSet(overBridge), bridgeOffset, oo);
                        top = RegionOps.Difference(RingInput.FromSet(top), FillRule.NonZero, RingInput.FromSet(bridges), FillRule.NonZero, ro);
                    }

                    float minW = Math.Max((extSpacing / 4f) + 10f, p.TopMinWidthNm / 4f);
                    long shrink = MedialAxisGeometry.RoundHalfAway(minW);
                    long grow = MedialAxisGeometry.RoundHalfAway(minW + (float)(perimeterWidth * 0.85));
                    top = RegionOps.Offset(RingInput.FromSet(RegionOps.Offset(RingInput.FromSet(top), -shrink, oo)), grow, oo);
                    top = RegionOps.Intersection(RingInput.FromSet(top), FillRule.NonZero, RingInput.FromSet(infillContour), FillRule.NonZero, ro);
                    // 顶面填充替代内墙（top_surface_expansion，与单顶墙同开）时内墙照整个墙内轮廓出，再剪去越入顶面的部分〔2.5.2〕；否则在非顶面区出。
                    bool clipOverTop = p.TopFillReplacesInnerWalls;
                    PolygonSet innerRegion = clipOverTop ? infillContour
                        : RegionOps.Difference(RingInput.FromSet(infillContour), FillRule.NonZero, RingInput.FromSet(top), FillRule.NonZero, ro);
                    if (wall0Inset != 0)
                    {
                        innerRegion = RegionOps.Offset(RingInput.FromSet(innerRegion), wall0Inset, oo);
                    }

                    var innerWtp = new WallToolPaths(innerRegion, perimeterSpacing, perimeterSpacing, innerLoopNumber + 1, 0, p.LayerHeightNm, prm, ro);
                    List<List<ExtrusionLine>> innerPerimeters = innerWtp.GetToolPaths();
                    if (clipOverTop)
                    {
                        List<Point2[]> keptOverTop = ArachneTopClip.ClipInnerWallsOverTop(innerPerimeters, top, perimeterWidth, ro, ct);
                        if (keptOverTop.Count > 0)
                        {
                            top = RegionOps.Difference(RingInput.FromSet(top), FillRule.NonZero, RingInput.FromRings(keptOverTop), FillRule.NonZero, ro with { AssumeCanonical = false });
                        }
                    }

                    if (perimeters.Count > 0)
                    {
                        foreach (List<ExtrusionLine> innerInset in innerPerimeters)
                        {
                            foreach (ExtrusionLine el in innerInset)
                            {
                                el.InsetIdx++;
                            }
                        }
                    }

                    perimeters = [.. perimeters, .. innerPerimeters];
                    infillContour = Union([.. WallGenerator.RingsOf(top), .. WallGenerator.RingsOf(innerWtp.GetInnerContour())], ro);
                }
                else
                {
                    var again = new WallToolPaths(last, extSpacing, perimeterSpacing, innerLoopNumber + 2, wall0Inset, p.LayerHeightNm, prm, ro);
                    perimeters = again.GetToolPaths();
                    infillContour = again.GetInnerContour();
                }
            }

            loopNumber = perimeters.Count - 1;
            List<ExtrusionLine> ordered = OrderExtrusions(perimeters, outerFirst);
            if (a.RawSequence == WallSequenceMode.InnerOuterInner && !firstLayer)
            {
                // 内—外—内只在首层以上做〔2.5.2 `PerimeterGenerator.cpp`〕；精确外墙只在内墙先时生效，这里恒不施加。
                ordered = ArachneInnerOuterInner.Reorder(ordered, extSpacing, perimeterSpacing);
            }

            Traverse(ordered, i, p, a, window, loops, lines, order, ro, si, deferPre);

            // 填充区（原版 process_arachne）。
            long spacing = perimeters.Count == 1 ? extSpacing2 : perimeterSpacing;
            if (infillContour.Count > 0 && RegionOps.Offset(RingInput.FromSet(infillContour), -MedialAxisGeometry.RoundHalfAway(spacing / 2.0), oo).Count == 0)
            {
                infillContour = PolygonSet.Empty;
            }

            long inset = loopNumber < 0 ? 0 : loopNumber == 0 ? extSpacing : perimeterSpacing;
            long topInset = AbsValue(a.TopBottomOverlapPercent, a.TopBottomOverlap, inset);
            inset = topmost || bottom ? AbsValue(a.TopBottomOverlapPercent, a.TopBottomOverlap, inset) : AbsValue(a.InfillOverlapPercent, a.InfillOverlap, inset);
            long wallBand = loopNumber < 0 ? 0 : extWidth + (loopNumber * perimeterSpacing);
            if (loopNumber >= 0 && wallBand - halfInfillBead < inset)
            {
                inset = wallBand - halfInfillBead;
            }

            PolygonSet notFilled = infillContour.Count == 0 ? PolygonSet.Empty : WallGenerator.SimplifiedRegion(infillContour, scaledResolution, ro, ct);
            long minSpacing = (long)(solidSpacing * (1.0 - Infill.GapFill.InsetOverlapTolerance));
            // 原版 offset2_ex（Clipper1，两步量 float、保留半 nm）〔Lix PerimeterGenerator.cpp〕：不用 Clipper2 两步、半值远离零取整，否则方形件填充区与原版差 nm，连接走向翻转。
            PolygonSet infillExp = notFilled.Count == 0 ? PolygonSet.Empty : Support.ClassicGeo.Offset2Ex(notFilled, (float)(-minSpacing / 2.0), (float)(inset + (minSpacing / 2.0)));
            PolygonSet noOverlap = notFilled.Count == 0 ? PolygonSet.Empty : Support.ClassicGeo.Offset2Ex(notFilled, (float)(-minSpacing / 2.0), (float)(+minSpacing / 2.0));
            if (top.Count > 0)
            {
                PolygonSet topGrown = topInset != 0 ? RegionOps.Offset(RingInput.FromSet(top), topInset, oo) : top;
                infillExp = Union([.. WallGenerator.RingsOf(infillExp), .. WallGenerator.RingsOf(topGrown)], ro);
                noOverlap = Union([.. WallGenerator.RingsOf(noOverlap), .. WallGenerator.RingsOf(top)], ro);
            }

            // 悬垂额外外墙〔2.5.2 apply_extra_perimeters(result.infill)，与 classic 同一实现〕：按本面填充区生成，排在本岛墙之前；占去的部分从至此为止的全部填充面扣除，无重叠填充区不扣。
            if (extraOn && infillExp.Count > 0)
            {
                ExtraOverhangPerimeters.Result extra = ExtraOverhangPerimeters.Generate(infillExp, window.OverhangLimitSet!, window.OverhangLimit!, p.WallLoopsSetting, p.OverhangSpacingNm, p.OverhangWidthNm, ro, ct, p.FrameOrigin);
                if (extra.Paths.Count > 0)
                {
                    foreach (Point2[] pts in extra.Paths)
                    {
                        if (p.ArcFitting)
                        {
                            Point2[] fitted = PathSimplification.OpenFit(pts, p.ResolutionNm, out PathArcs? arcs);
                            extras.Add(new WallOverhangPerimeter(i, fitted, p.OuterWidthNm) { Arcs = arcs });
                        }
                        else
                        {
                            extras.Add(new WallOverhangPerimeter(i, PathSimplification.Open(pts, p.ResolutionNm), p.OuterWidthNm));
                        }
                    }

                    if (extra.Filled.Count > 0)
                    {
                        infillExp = Minus(infillExp, extra.Filled, ro);
                        for (int k = 0; k < surfaceWalls.Count; k++)
                        {
                            surfaceWalls[k] = surfaceWalls[k] with { ArachneFill = Minus(surfaceWalls[k].ArachneFill!, extra.Filled, ro) };
                        }

                        if (counterboreFill is not null)
                        {
                            for (int k = 0; k < counterboreFill.Length; k++)
                            {
                                counterboreFill[k] = Minus(counterboreFill[k], extra.Filled, ro);
                            }
                        }
                    }
                }
            }

            surfaceWalls.Add(p.Loops == 0 && perimeters.Count == 0 // wall_loops = 0 照原版：无墙，不施加顶面单墙〔Lix：loop_number = −1 不改〕
                ? new IslandWalls(i, 0, false, infillContour, p.InnerWidthNm) { ArachneFill = infillExp, ArachneNoOverlap = noOverlap }
                : new IslandWalls(i, Math.Max(1, perimeters.Count), top.Count > 0 || (topmost && oneWallTop), infillContour, p.InnerWidthNm)
            {
                ArachneFill = infillExp,
                ArachneNoOverlap = noOverlap,
            });
        }

        MergeIslands(islands, surfaceWalls, counterboreFill, p.InnerWidthNm, ro);

        Int128 overhangArea2 = Int128.Zero;
        if (p.DetectOverhang)
        {
            overhangArea2 = window.LowerGrown.Count == 0 ? rUncomp.Area2()
                : RegionOps.Difference(RingInput.FromSet(rUncomp), FillRule.NonZero, RingInput.FromSet(window.LowerGrown), FillRule.NonZero, ro).Area2();
        }

        if (deferPre is not null)
        {
            // 悬空墙最后打印：逐面标记（arachne 没有无上级环）。
            UnsupportedWalls.Mark(loops, lines, deferPre, UnsupportedWalls.TouchDistanceNm(p), p.DeferBatch, p.DetectOverhang, null);
        }

        return new RegionWalls(loops, islands, default, [], overhangArea2, p.DetectOverhang)
        {
            Lines = lines,
            ArachneOrder = order,
            Seam = new SeamSettings(p.Seam, p.StaggeredInnerSeams, p.NozzleNm, p.WipeBeforeExternalLoop, p.WipeInward),
            Order = p.Order,
            SmallPerimeterLengthNm = p.SmallPerimeterLengthNm,
            SmallPerimeterInnerLengthNm = p.SmallPerimeterInnerLengthNm,
            OverhangPerimeters = extras,
            Scarf = p.Scarf, // 斜接缝：写出端与 classic 同一实现（P7 ScarfLoop，按逐段线宽出斜坡）〔2.5.2 `GCode.cpp` extrude_loop 不分墙生成器〕
        };
    }

    private static PolygonSet Minus(PolygonSet a, PolygonSet b, in RegionOptions ro) =>
        a.Count == 0 || b.Count == 0 ? a : RegionOps.Difference(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(b), FillRule.NonZero, ro);

    /// <summary>各面的结果归岛：没有沉孔桥改写时面即岛；改写后一岛可有多面（墙内轮廓、填充区、无重叠区求并，圈数取大、顶面标记取或），没有面的岛（整块挖给填充）只交沉孔桥填充。</summary>
    private static void MergeIslands(IslandWalls[] islands, List<IslandWalls> surfaceWalls, PolygonSet[]? counterboreFill, long innerWidthNm, in RegionOptions ro)
    {
        var groups = new List<IslandWalls>?[islands.Length];
        foreach (IslandWalls w in surfaceWalls)
        {
            if (w.Island >= 0 && w.Island < islands.Length)
            {
                (groups[w.Island] ??= []).Add(w);
            }
        }

        for (int i = 0; i < islands.Length; i++)
        {
            List<IslandWalls>? g = groups[i];
            IslandWalls merged;
            if (g is null)
            {
                merged = new IslandWalls(i, 0, false, PolygonSet.Empty, innerWidthNm) { ArachneFill = PolygonSet.Empty, ArachneNoOverlap = PolygonSet.Empty };
            }
            else if (g.Count == 1)
            {
                merged = g[0];
            }
            else
            {
                var inner = new List<Point2[]>();
                var fill = new List<Point2[]>();
                var noOverlap = new List<Point2[]>();
                int loops = 0;
                bool top = false;
                foreach (IslandWalls w in g)
                {
                    inner.AddRange(WallGenerator.RingsOf(w.InnerBoundary));
                    fill.AddRange(WallGenerator.RingsOf(w.ArachneFill ?? PolygonSet.Empty));
                    noOverlap.AddRange(WallGenerator.RingsOf(w.ArachneNoOverlap ?? PolygonSet.Empty));
                    loops = Math.Max(loops, w.EffectiveLoops);
                    top |= w.TopOneWall;
                }

                merged = new IslandWalls(i, loops, top, Union(inner, ro), innerWidthNm) { ArachneFill = Union(fill, ro), ArachneNoOverlap = Union(noOverlap, ro) };
            }

            islands[i] = counterboreFill is null ? merged : merged with { CounterboreFill = counterboreFill[i] };
        }
    }

    private static PolygonSet Union(List<Point2[]> rings, in RegionOptions ro) =>
        rings.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, ro with { AssumeCanonical = false });

    /// <summary>原版 ConfigOptionFloatOrPercent::get_abs_value(unscale(inset)) 再 scale_、截断。</summary>
    private static long AbsValue(bool percent, double value, long insetNm) =>
        percent ? (long)(value * (insetNm * 1e-6) / 100.0 / 1e-6) : (long)(value / 1e-6);

    /// <summary>墙线次序（原版 process_arachne）：按圈序（内墙先时倒序）列出全部墙线；相邻圈先后约束；从首条墙线首点起，每次在未被阻塞的墙线中取首点最近者（候选先按"是否闭合"排序，开放线在前）。</summary>
    private static List<ExtrusionLine> OrderExtrusions(List<List<ExtrusionLine>> perimeters, bool outerFirst)
    {
        var all = new List<ExtrusionLine>();
        int start = outerFirst ? 0 : perimeters.Count - 1, end = outerFirst ? perimeters.Count : -1, dir = outerFirst ? 1 : -1;
        for (int k = start; k != end; k += dir)
        {
            all.AddRange(perimeters[k]);
        }

        var result = new List<ExtrusionLine>(all.Count);
        if (all.Count == 0)
        {
            return result;
        }

        HashSet<(int Before, int After)> constraints = WallToolPaths.GetRegionOrder(all, outerFirst);
        var blocked = new int[all.Count];
        var blocking = new List<int>[all.Count];
        for (int i = 0; i < all.Count; i++)
        {
            blocking[i] = [];
        }

        var pairs = new List<(int Before, int After)>();
        foreach ((int b, int af) in (IEnumerable<(int, int)>)constraints)
        {
            pairs.Add((b, af));
        }

        (int, int)[] sortedPairs = [.. pairs];
        StableSort.Sort(sortedPairs, Comparer<(int, int)>.Create(static (x, y) => x.Item1 != y.Item1 ? x.Item1.CompareTo(y.Item1) : x.Item2.CompareTo(y.Item2)));
        foreach ((int b, int af) in sortedPairs)
        {
            blocked[af]++;
            blocking[b].Add(af);
        }

        var processed = new bool[all.Count];
        Point2 current = all[0].Count > 0 ? all[0].Junctions[0].P : default;
        while (result.Count < all.Count)
        {
            int best = 0;
            double bestDist = double.MaxValue;
            bool bestClosed = false;
            var candidates = new List<int>();
            for (int c = 0; c < all.Count; c++)
            {
                if (!processed[c] && blocked[c] == 0)
                {
                    candidates.Add(c);
                }
            }

            int[] sortedCandidates = [.. candidates];
            StableSort.Sort(sortedCandidates, Comparer<int>.Create((x, y) => all[x].IsClosed.CompareTo(all[y].IsClosed)));
            foreach (int c in sortedCandidates)
            {
                ExtrusionLine path = all[c];
                if (path.Count == 0)
                {
                    if (bestDist == double.MaxValue)
                    {
                        best = c;
                        bestClosed = path.IsClosed;
                    }

                    continue;
                }

                Point2 cp = path.Junctions[0].P;
                double dx = current.X - (double)cp.X, dy = current.Y - (double)cp.Y;
                double dist = Math.Sqrt((dx * dx) + (dy * dy));
                if (dist < bestDist && (path.IsClosed || bestDist != double.MaxValue || !bestClosed))
                {
                    best = c;
                    bestDist = dist;
                    bestClosed = path.IsClosed;
                }
            }

            ExtrusionLine chosen = all[best];
            result.Add(chosen);
            processed[best] = true;
            foreach (int u in blocking[best])
            {
                blocked[u]--;
            }

            if (chosen.Count > 0)
            {
                current = chosen.IsClosed ? chosen.Junctions[0].P : chosen.Junctions[^1].P;
            }
        }

        return result;
    }

    /// <summary>一段定宽路径（原版 ExtrusionPath）：点列、线宽（nm）、是否 Overhang wall。</summary>
    private readonly record struct Piece(List<Point2> Points, long WidthNm, bool Overhang, PathArcs? Arcs = null);

    /// <summary>原版 traverse_extrusions：墙线 → 环 / 串，按次序追加；岛内只有两条墙线且有孔线时照原版把已收集的实体整体倒序。</summary>
    private static void Traverse(List<ExtrusionLine> ordered, int island, in WallParameters p, ArachneSettings a, in AdjacentLayers window, List<WallLoop> loops, List<WallLine> lines, List<int> order, in RegionOptions ro, int surface = 0, UnsupportedWalls.Geometry? pre = null)
    {
        var entities = new List<int>();
        bool split = p.DetectOverhang && window.OverhangLimit is not null;

        // 悬垂反向〔2.5.2 reorient_perimeters〕：奇数层按本面判陡悬垂，轮廓与孔各一个标志；本面墙线全部处理完后再把对应类型的环整体反向。螺旋层不反向。
        bool overhangsReverse = p.OverhangReverse && p.LayerId % 2 == 1 && !p.Spiral; // 原版 layer_id 含筏
        bool steepContour = false, steepHole = false;
        var limits = new Dictionary<long, PolygonSet>();
        var pending = new List<PendingLoop>();
        foreach (ExtrusionLine ex in ordered)
        {
            if (ex.Count == 0)
            {
                continue;
            }

            bool isContour = ex.IsContour();
            if (p.Fuzzy is { } fz)
            {
                // 绒毛皮〔Lix `PerimeterGenerator.cpp`：开放线按外轮廓，闭合线按 is_contour；就地改写结点〕。
                Fuzzy.FuzzySkin.ApplyFuzzySkin(ex, fz, !ex.IsClosed || isContour, ex.IsClosed);
            }

            List<Piece> pieces = Pieces(ex, split ? window.OverhangLimit : null, p.LayerHeightNm);
            if (overhangsReverse)
            {
                bool exContour = ex.IsClosed && isContour; // 原版 pg_extrusion.is_contour：开放线为假，计入孔
                if (split)
                {
                    if (p.Fuzzy is { HasFuzzySkin: true } fuzzy)
                    {
                        if (exContour)
                        {
                            steepContour = true;
                        }
                        else if (fuzzy.HasFuzzyHole)
                        {
                            steepHole = true;
                        }
                    }

                    if (!(exContour ? steepContour : steepHole) && SteepOverhang(pieces, window.LowerUnion, p, limits, ro))
                    {
                        if (exContour)
                        {
                            steepContour = true;
                        }
                        else
                        {
                            steepHole = true;
                        }
                    }

                    if (pieces.Exists(static pc => pc.Overhang))
                    {
                        if (exContour)
                        {
                            steepContour = true;
                        }
                        else
                        {
                            steepHole = true;
                        }
                    }
                }
                else if (!p.DetectOverhang)
                {
                    steepContour = steepHole = true; // 未开悬垂检测时一律反向
                }
            }

            if (pieces.Count == 0)
            {
                continue;
            }

            if (split && !ex.IsClosed)
            {
                pieces = OrientOpen(pieces);
            }

            int wallIndex = ex.InsetIdx + 1;
            long nominal = wallIndex == 1 ? p.OuterWidthNm : p.InnerWidthNm;
            // 悬空墙最后打印的锚按简化之前的路径。
            Point2[][]? prePieces = pre is null ? null : pieces.ConvertAll(static pc => pc.Points.ToArray()).ToArray();
            for (int k = 0; k < pieces.Count; k++)
            {
                if (p.ArcFitting)
                {
                    // 开圆弧拟合时各路径各自拟合并简化〔Lix LayerRegion.cpp〕。
                    Point2[] fitted = PathSimplification.OpenFit([.. pieces[k].Points], p.ResolutionNm, out PathArcs? pieceArcs);
                    pieces[k] = pieces[k] with { Points = [.. fitted], Arcs = pieceArcs };
                }
                else
                {
                    pieces[k] = pieces[k] with { Points = [.. PathSimplification.Open([.. pieces[k].Points], p.ResolutionNm)] };
                }
            }

            if (ex.IsClosed && TryLoop(pieces, out Point2[] ring, out long[] widths, out bool[] flags))
            {
                Point2 anchorVertex = ring[0]; // 原版挤出环首点为挤出线的首点，反向不改首点
                bool ccw = !p.Clockwise;
                if (ccw == (isContour || ordered.Count == 2))
                {
                    if (ArachneMath.IsClockwise(ring))
                    {
                        ReverseLoop(ref ring, ref widths, ref flags);
                    }
                }
                else if (!ArachneMath.IsClockwise(ring))
                {
                    ReverseLoop(ref ring, ref widths, ref flags);
                }

                pending.Add(new PendingLoop(ring, widths, flags, anchorVertex, MergeArcs(pieces, 0, pieces.Count), nominal, wallIndex, isContour) { Pre = prePieces });
                entities.Add(loops.Count + pending.Count - 1);
                bool thinWallHole = !isContour && ordered.Count == 2;
                if (thinWallHole && a.RawSequence != WallSequenceMode.OuterInner && !p.BrimOuterWallsFirst) // 2.5.2：首层 brim 外墙先时不倒序
                {
                    entities.Reverse();
                }
            }
            else
            {
                // 开放线：相邻路径首尾相接时同属一串（原版 ExtrusionMultiPath），不相接处另起。
                int startPiece = 0;
                for (int k = 1; k <= pieces.Count; k++)
                {
                    if (k == pieces.Count || pieces[k - 1].Points[^1] != pieces[k].Points[0])
                    {
                        if (OpenLine(pieces, startPiece, k, wallIndex, island) is WallLine wl)
                        {
                            pre?.Add(wl, surface, prePieces![startPiece..k]);
                            lines.Add(wl);
                            entities.Add(~(lines.Count - 1));
                        }

                        startPiece = k;
                    }
                }
            }
        }

        foreach (PendingLoop pl in pending)
        {
            Point2[] ring = pl.Ring;
            long[] widths = pl.Widths;
            bool[] flags = pl.Flags;
            if (overhangsReverse && (pl.IsContour ? steepContour : steepHole))
            {
                // reorient_perimeters：只反向内墙时含外墙段（非 Overhang wall 的外墙路径）的环不反向。
                bool isExternal = p.ReverseInternalOnly && pl.WallIndex == 1 && Array.IndexOf(flags, false) >= 0;
                if (!isExternal)
                {
                    ReverseLoop(ref ring, ref widths, ref flags);
                }
            }

            int seam = WallGenerator.SeamIndex(ring);
            int printEndIndex = SeamGap.PrintEnd(ring, seam, p.SeamGapNm, out Point2 printEnd);
            PathArcs? arcs = pl.Arcs;
            if (arcs is not null && printEndIndex >= 0)
            {
                arcs = arcs.ClipEnd(ring[printEndIndex], ring[(printEndIndex + 1) % ring.Length], ref printEnd);
            }

            bool anyOverhang = Array.IndexOf(flags, true) >= 0;
            loops.Add(new WallLoop(ring, seam, pl.Nominal, pl.WallIndex, pl.IsContour ? LoopKind.Contour : LoopKind.Hole, island, printEndIndex < 0 ? 0 : p.SeamGapNm, printEndIndex, printEnd)
            {
                SegmentWidths = widths,
                OverhangSegments = anyOverhang ? flags : null,
                Arcs = arcs,
                ClipperAnchor = Array.IndexOf(ring, pl.Anchor),
            });
            if (pre is not null && pl.Pre is { } pp)
            {
                pre.Add(loops[^1], surface, pp);
            }
        }

        order.AddRange(entities);
    }

    /// <summary>本面一条闭合墙线定向后的环，等本面陡悬垂标志求出（悬垂反向）后再落成 <see cref="WallLoop"/>。</summary>
    private sealed record PendingLoop(Point2[] Ring, long[] Widths, bool[] Flags, Point2 Anchor, PathArcs? Arcs, long Nominal, int WallIndex, bool IsContour)
    {
        /// <summary>简化之前的各段路径（悬空墙最后打印的锚）；开关为 0 时为 null。</summary>
        public Point2[][]? Pre { get; init; }
    }

    /// <summary>陡悬垂判定〔2.5.2 detect_steep_overhang〕：本墙线在区内的各路径按线宽从小到大分组，阈值 t = overhang_reverse_threshold（百分比相对该组线宽）；t &lt; 1e-4 mm
    /// 即陡；否则有部分落在 U⁻ ⊕ (t − w/2)（miter 3）之外即陡。</summary>
    private static bool SteepOverhang(List<Piece> pieces, PolygonSet lower, in WallParameters p, Dictionary<long, PolygonSet> limits, in RegionOptions ro)
    {
        var byWidth = new SortedDictionary<long, List<Point2[]>>();
        foreach (Piece pc in pieces)
        {
            if (pc.Overhang)
            {
                continue;
            }

            if (!byWidth.TryGetValue(pc.WidthNm, out List<Point2[]>? group))
            {
                byWidth.Add(pc.WidthNm, group = []);
            }

            group.Add([.. pc.Points]);
        }

        foreach ((long w, List<Point2[]> group) in byWidth)
        {
            double threshold = p.ReverseThresholdPercent is double pct ? pct * w / 100.0 : p.ReverseThresholdNm;
            if (threshold < 100)
            {
                return true;
            }

            long off = (long)Math.Floor(threshold - (0.5 * w) + 0.5);
            if (!limits.TryGetValue(off, out PolygonSet? limit))
            {
                limit = lower.Count == 0 ? PolygonSet.Empty
                    : RegionOps.Offset(RingInput.FromSet(lower), off, new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = ro });
                limits.Add(off, limit);
            }

            PolylineSet outside = limit.Count == 0
                ? new PolylineSet([.. group])
                : RegionOps.ClipPolylines(PolylineInput.FromLines(group), RingInput.FromSet(limit), FillRule.NonZero, ClipKeep.Outside, ro);
            for (int k = 0; k < outside.Count; k++)
            {
                ReadOnlySpan<Point2> seg = outside[k];
                for (int j = 1; j < seg.Length; j++)
                {
                    if (seg[j] != seg[j - 1])
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static void ReverseLoop(ref Point2[] ring, ref long[] widths, ref bool[] flags)
    {
        // 环 p0 … p(n−1)，第 i 段 pi → p(i+1)。倒序后第 j 段为原第 n−2−j 段（末段回首点不变位置）：用 q_j = p(n−1−j)。
        int n = ring.Length;
        var r = new Point2[n];
        var w = new long[n];
        var f = new bool[n];
        for (int j = 0; j < n; j++)
        {
            r[j] = ring[n - 1 - j];
        }

        for (int j = 0; j < n; j++)
        {
            // q_j → q_(j+1) = p(n−1−j) → p(n−2−j)，即原第 (n−2−j) mod n 段反向。
            int src = ((n - 2 - j) % n + n) % n;
            w[j] = widths[src];
            f[j] = flags[src];
        }

        ring = r;
        widths = w;
        flags = f;
    }

    /// <summary>
    /// 把闭合墙线的各段拼成环：逐段取起点、线宽与悬垂标记，跳过零长段；最后一段的终点不回到首点时补作一个顶点（闭合段沿用末段线宽）。
    /// 不足 3 点时失败（改作开放线）。
    /// </summary>
    private static bool TryLoop(List<Piece> pieces, out Point2[] ring, out long[] widths, out bool[] flags)
    {
        var pts = new List<Point2>();
        var ws = new List<long>();
        var fs = new List<bool>();
        foreach (Piece pc in pieces)
        {
            for (int k = 0; k + 1 < pc.Points.Count; k++)
            {
                Point2 s = pc.Points[k], e = pc.Points[k + 1];
                if (s == e)
                {
                    continue;
                }

                pts.Add(s);
                ws.Add(pc.WidthNm);
                fs.Add(pc.Overhang);
            }
        }

        Point2 lastEnd = default;
        bool haveEnd = false;
        for (int k = pieces.Count - 1; k >= 0 && !haveEnd; k--)
        {
            if (pieces[k].Points.Count > 0)
            {
                lastEnd = pieces[k].Points[^1];
                haveEnd = true;
            }
        }

        if (haveEnd && pts.Count > 0 && lastEnd != pts[0] && lastEnd != pts[^1])
        {
            pts.Add(lastEnd);
            ws.Add(ws[^1]);
            fs.Add(fs[^1]);
        }

        ring = [.. pts];
        widths = [.. ws];
        flags = [.. fs];
        return ring.Length >= 3;
    }

    /// <summary>各路径的圆弧链合在一起；都没有时为 null。</summary>
    private static PathArcs? MergeArcs(List<Piece> pieces, int from, int to)
    {
        PathArcs? arcs = null;
        for (int k = from; k < to; k++)
        {
            arcs = PathArcs.Merge(arcs, pieces[k].Arcs);
        }

        return arcs;
    }

    private static WallLine? OpenLine(List<Piece> pieces, int from, int to, int wallIndex, int island)
    {
        var pts = new List<Point2>();
        var ws = new List<long>();
        var fs = new List<bool>();
        for (int k = from; k < to; k++)
        {
            List<Point2> q = pieces[k].Points;
            for (int j = 0; j < q.Count; j++)
            {
                if (pts.Count > 0 && pts[^1] == q[j])
                {
                    continue;
                }

                if (pts.Count > 0)
                {
                    ws.Add(pieces[k].WidthNm);
                    fs.Add(pieces[k].Overhang);
                }

                pts.Add(q[j]);
            }
        }

        if (pts.Count < 2)
        {
            return null;
        }

        bool any = fs.Contains(true);
        return new WallLine([.. pts], [.. ws], wallIndex, island) { OverhangSegments = any ? fs : null, Arcs = MergeArcs(pieces, from, to) };
    }

    /// <summary>开放线切分后的起点（原版 process_arachne：在只出现一次的端点中优先非悬垂者）。原版遍历 <c>unordered_map&lt;Point, PointInfo, PointHash&gt;</c>，次序照比对基准的
    /// Windows 构建（MSVC STL，<see cref="MsvcHashMap{TKey, TValue}"/>）；libc++ 按插入次序倒序遍历。例：两端点各落空桶、先插首点时，libc++ 先遇到末点，MSVC
    /// 先遇到首点，起点相反。再从起点贪心串接各段。</summary>
    private static List<Piece> OrientOpen(List<Piece> pieces)
    {
        var info = new MsvcHashMap<Point2, (int Count, bool Overhang)>(static p => unchecked((ulong)((((89L * 31) + p.X) * 31) + p.Y)));
        void Add(Point2 q, bool overhang)
        {
            (int count, bool oh) = info.TryGetValue(q, out (int Count, bool Overhang) v) ? v : (0, false);
            info[q] = (count + 1, oh || overhang);
        }

        // 原版 paths 次序：先区内各段（裁剪结果次序），后区外各段。每段先首点、后末点（原版 ++map[first]、++map[last]，悬垂段再置标记，不新增键）。
        foreach (bool pass in (ReadOnlySpan<bool>)[false, true])
        {
            foreach (Piece pc in pieces)
            {
                if (pc.Overhang == pass)
                {
                    Add(pc.Points[0], pc.Overhang);
                    Add(pc.Points[^1], pc.Overhang);
                }
            }
        }

        Point2 start = pieces[0].Points[0];
        foreach ((Point2 key, (int count, bool overhang)) in info.InOrder())
        {
            if (count == 1)
            {
                start = key;
                if (!overhang)
                {
                    break;
                }
            }
        }

        // 串接：各段首尾相接成一条线，起点在一端时整线按起点方向输出。
        if (start == pieces[^1].Points[^1] && start != pieces[0].Points[0])
        {
            var rev = new List<Piece>(pieces.Count);
            for (int k = pieces.Count - 1; k >= 0; k--)
            {
                var q = new List<Point2>(pieces[k].Points);
                q.Reverse();
                rev.Add(pieces[k] with { Points = q });
            }

            return rev;
        }

        return pieces;
    }

    /// <summary>墙线 → 定宽路径（原版 clip_extrusion + extrusion_paths_append）：<paramref name="limit"/> 非空时在界线交点处插点（线宽按位置线性插值）并按段中点分区内 /
    /// 区外；同区的连续各段为一条变宽折线，按 thick_polyline_to_multi_path 拆成定宽路径（线宽差 0.05 mm 内合并）。</summary>
    private static List<Piece> Pieces(ExtrusionLine ex, EdgeTree? limit, long heightNm)
    {
        var pts = new List<Point2>(ex.Count);
        var ws = new List<double>(ex.Count);
        foreach (Junction j in ex.Junctions)
        {
            pts.Add(j.P);
            ws.Add(j.W);
        }

        var segFlags = new List<bool>();
        if (limit is not null)
        {
            var np = new List<Point2> { pts[0] };
            var nw = new List<double> { ws[0] };
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                Point2 a = pts[i], b = pts[i + 1];
                if (!limit.IsEmpty && a != b)
                {
                    List<double> ts = limit.Crossings(a, b);
                    StableSort.Sort(ts);
                    foreach (double t in ts)
                    {
                        var q = new Point2(MedialAxisGeometry.RoundHalfAway(a.X + (t * (b.X - a.X))), MedialAxisGeometry.RoundHalfAway(a.Y + (t * (b.Y - a.Y))));
                        if (q != np[^1] && q != b)
                        {
                            np.Add(q);
                            nw.Add(ws[i] + (t * (ws[i + 1] - ws[i])));
                        }
                    }
                }

                np.Add(b);
                nw.Add(ws[i + 1]);
            }

            pts = np;
            ws = nw;
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                double mx = (pts[i].X + (double)pts[i + 1].X) / 2, my = (pts[i].Y + (double)pts[i + 1].Y) / 2;
                segFlags.Add(limit.IsEmpty || !limit.Contains(mx, my));
            }
        }
        else
        {
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                segFlags.Add(false);
            }
        }

        var result = new List<Piece>();
        int runStart = 0;
        for (int i = 1; i <= segFlags.Count; i++)
        {
            if (i == segFlags.Count || segFlags[i] != segFlags[runStart])
            {
                MultiPath(pts, ws, runStart, i, segFlags.Count > 0 && segFlags[runStart], heightNm, result);
                runStart = i;
            }
        }

        return result;
    }

    /// <summary>原版 thick_polyline_to_multi_path（tolerance = 0.05 mm，merge_tolerance = SCALED_EPSILON）：段 [from, to) 的变宽折线。</summary>
    private static void MultiPath(List<Point2> pts, List<double> ws, int from, int to, bool overhang, long heightNm, List<Piece> output)
    {
        const double Tolerance = 50_000;
        const double Merge = ArachneMath.ScaledEpsilon;
        var lines = new List<(Point2 A, Point2 B, double Wa, double Wb)>();
        for (int i = from; i < to; i++)
        {
            lines.Add((pts[i], pts[i + 1], ws[i], ws[i + 1]));
        }

        float hF = (float)(heightNm * 1e-6);
        List<Point2>? path = null;
        float pathWidth = 0;
        var done = new List<(List<Point2> Pts, float W)>();
        for (int i = 0; i < lines.Count; i++)
        {
            (Point2 a, Point2 b, double wa, double wb) = lines[i];
            double len = Math.Sqrt(((b.X - (double)a.X) * (b.X - (double)a.X)) + ((b.Y - (double)a.Y) * (b.Y - (double)a.Y)));
            if (len < ArachneMath.ScaledEpsilon)
            {
                if (path is not null)
                {
                    path[^1] = b;
                }
                else if (i + 1 < lines.Count)
                {
                    lines[i + 1] = (a, lines[i + 1].B, lines[i + 1].Wa, lines[i + 1].Wb);
                }
                else if (done.Count > 0)
                {
                    done[^1].Pts[^1] = b;
                }

                continue;
            }

            double delta = Math.Abs(wa - wb);
            if (delta > Tolerance)
            {
                int segments = (int)Math.Ceiling(delta / Tolerance);
                double segLen = len / segments;
                double ux = (b.X - (double)a.X) / len, uy = (b.Y - (double)a.Y) / len;
                var pp = new Point2[segments + 1];
                var w = new double[segments * 2];
                pp[0] = a;
                w[0] = wa;
                for (int j = 1; j < segments; j++)
                {
                    pp[j] = new Point2((long)(a.X + (ux * (j * segLen))), (long)(a.Y + (uy * (j * segLen))));
                    double wj = wa + ((j * segLen) * (wb - wa) / len);
                    w[(2 * j) - 1] = wj;
                    w[2 * j] = wj;
                }

                pp[segments] = b;
                w[(2 * segments) - 1] = wb;
                lines.RemoveAt(i);
                for (int j = 0; j < segments; j++)
                {
                    lines.Insert(i + j, (pp[j], pp[j + 1], w[2 * j], w[(2 * j) + 1]));
                }

                i--;
                continue;
            }

            double wMax = Math.Max(wa, wb);
            float width = (float)(wMax * 1e-6) + (hF * (float)OneMinusQuarterPi);
            if (path is null)
            {
                path = [a, b];
                pathWidth = width;
            }
            else if (Math.Abs(pathWidth - width) / 1e-6 <= Merge)
            {
                path.Add(b);
            }
            else
            {
                done.Add((path, pathWidth));
                path = null;
                i--;
            }
        }

        if (path is { Count: >= 2 })
        {
            done.Add((path, pathWidth));
        }

        foreach ((List<Point2> q, float w) in done)
        {
            // 线宽小于层厚照原版照出（with_width 后 w = 宽 + γh > γh，线距为正）〔Lix `VariableWidth.cpp`〕。
            long widthNm = (long)Math.Floor(((double)w * 1e6) + 0.5);
            output.Add(new Piece(q, widthNm, overhang));
        }
    }
}
