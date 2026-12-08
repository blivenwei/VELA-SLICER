using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using SlicerNet.Core.Geo.SegmentVoronoi;
using SlicerNet.Core.Geo.Simplification;
using SlicerNet.Core.Infill;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Brim;

/// <summary>
/// 物体 brim 的几何：纯函数，任务坐标 nm；偏置与布尔照原版走 Clipper1 兼容通道，连接方式照原版各处的取法。
/// 〔Lix Brim.cpp：brim 区、不出 brim 区与扣除、成对内缩出圈；ClipperUtils.cpp：由外向内的嵌套〕。
/// </summary>
internal static class BrimGeometry
{
    /// <summary>出圈的简化容差 0.0125 mm。</summary>
    internal const long SimplifyToleranceNm = 12_500;

    /// <summary>可打印区外侧不出 brim 的环带宽 30 mm。</summary>
    internal const long BedBandNm = 30_000_000;

    /// <summary>
    /// 实例之间的附加间隔 δ = 2 × 简化容差：出圈后的简化只删点，凹处的弦向外偏最多一个容差，
    /// 两个相邻实例的圈各偏一次，最多压叠 2 × 容差，超过 P7c 的 d = 5 µm。后到实例的 brim 区与先到实例的 brim 区、
    /// 与其他物体的 E ⊕ g、与塔 / 支撑占地之间各多留 δ，自己物体的 E ⊕ g 不变（内缘与原版相同）。
    /// </summary>
    internal const long SeparationNm = 2 * SimplifyToleranceNm;

    /// <summary>
    /// 一个实例的输入：<see cref="Outline"/> 为第 0 层参照轮廓 E_i（XY 补偿后、象脚补偿前，各区域之并，规范形式），<see cref="IslandWidthsNm"/> 与其岛一一对应
    /// （外圈宽度，0 表示该岛不出外圈 brim）。<see cref="GapNm"/> 为该物体的 <c>brim_object_gap</c>（null 取 <see cref="Settings.GapNm"/>）；
    /// <see cref="Shape"/> 为该物体的 brim 形状（null 为只出外圈）。brim 键逐物体生效。
    /// </summary>
    internal readonly record struct InstanceInput(ObjectRef Owner, FilamentId Filament, PolygonSet Outline, IReadOnlyList<long> IslandWidthsNm, long? GapNm = null, BrimShape? Shape = null)
    {
        internal bool HasOuter => Shape?.Outer ?? true;

        internal bool HasInner => Shape?.Inner ?? false;
    }

    /// <summary>
    /// 一个物体的 brim 形状：<see cref="Outer"/>、<see cref="Inner"/> 为出不出外圈与内孔 brim，两者皆否即 no_brim；<see cref="InnerWidthNm"/> 为内孔宽度 W = ⌊brim_width / 2p⌋·2p；
    /// <see cref="Ears"/> 非空时外圈与内孔都改出耳朵（brim_ears）；<see cref="PaintedEars"/> 非空（可为空表）时都改出手绘耳朵（painted），不看岛宽度。
    /// </summary>
    internal sealed record BrimShape(bool Outer, bool Inner, long InnerWidthNm, BrimEars? Ears)
    {
        /// <summary>本实例的手绘耳朵（任务坐标）；不是 painted 时为 null。</summary>
        internal IReadOnlyList<PaintedEar>? PaintedEars { get; init; }
    }

    /// <summary>耳朵参数：<c>brim_ears_detection_length</c>（nm，0 为不抽稀）与 <c>brim_ears_max_angle</c>（度）。</summary>
    internal sealed record BrimEars(long DetectionNm, double MaxAngleDeg);

    /// <summary>耳朵是正 24 边形（Lix POLY_SIDE_COUNT）。</summary>
    private const int EarSides = 24;

    /// <summary>全盘参数：<see cref="GapNm"/> = <c>brim_object_gap</c>，w、p 为 brim 线宽与线距，<see cref="Blocked"/> 为塔占地上界与第 0 层支撑占地之并，<see cref="Bed"/> 为可打印区（任务坐标；null 表示不裁剪）。</summary>
    /// <param name="BandBedOf">该 brim 耗材所在头的区域（任务坐标、逆时针）；null 或返回 null 时床外环带按 <paramref name="Bed"/>。</param>
    /// <param name="Combine"><c>combine_brims</c> = 1：不做先到先得扣除，互相挨着的实例 brim 合成一份。</param>
    /// <param name="ResolutionNm"><c>resolution</c>（nm，合并 brim 的清理偏置用）。</param>
    internal readonly record struct Settings(long GapNm, long LineWidthNm, long SpacingNm, PolygonSet Blocked, Point2[]? Bed, Func<FilamentId, Point2[]?>? BandBedOf = null, bool Combine = false, double ResolutionNm = 10_000);

    /// <summary>原版 SCALED_RESOLUTION = RESOLUTION / SCALING_FACTOR（双精度）：brim 圆角的弧容差与出圈的 Douglas–Peucker 容差。</summary>
    private const double Resolution = 0.0125 / 0.000001;

    private const double MiterLimit = 3.0;

    /// <summary>
    /// 七步〔Lix Brim.cpp outer_inner_brim_area、make_brim〕，几何运算一律走 Clipper1 兼容通道，环保持库输出的起点与先后：
    /// 各岛 brim 区 → 不出 brim 区（闭运算按斜接）→ 扣除 → 孤立块剔除 → 按实例 ID 先到先得扣除（combine_brims = 0）→ 可打印区裁剪 → 出圈 → 归属断言。输入须按实例 ID 升序。
    /// </summary>
    internal static List<InstanceBrim> Build(IReadOnlyList<InstanceInput> instances, in Settings s, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(instances);
        long p = s.SpacingNm;
        float pf = p; // 原版 float(flow.scaled_spacing())

        // 1–2：各岛的 brim 区（原版逐岛追加，不求并）与本物体的不出 brim 区。
        var areas = new List<Polygon>[instances.Count];
        var noBrim = new List<Polygon>();
        var islandPaths = new List<List<C1.IntPoint>>();
        for (int i = 0; i < instances.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            InstanceInput inst = instances[i];
            if (inst.IslandWidthsNm.Count != inst.Outline.Count)
            {
                throw new PipelineFailureException("brim island widths do not match the outline islands (D-BRIM-001 4)");
            }

            var area = new List<Polygon>();
            float g = inst.GapNm ?? s.GapNm; // 原版 brim_offset 为 float
            BrimEars? ears = inst.Shape?.Ears;
            IReadOnlyList<PaintedEar>? painted = inst.Shape?.PaintedEars;
            List<List<C1.IntPoint>>? paintedDiscs = painted is null ? null : ToPaths(PaintedDiscs(painted));
            for (int k = 0; k < inst.Outline.Count; k++)
            {
                Polygon island = inst.Outline[k];
                float wk = inst.IslandWidthsNm[k];
                List<C1.IntPoint> contour = Clipper1Ops.ToPath(island.Outer);
                List<List<C1.IntPoint>> holesRev = ReversedHoles(island);
                if (inst.HasOuter && (paintedDiscs is { Count: > 0 } || (paintedDiscs is null && wk > 0)))
                {
                    // 内外边界同一多边形起算：E ⊕ g，再在其上外扩宽度（两次偏置）；耳朵时外边界改为耳朵（手绘不看宽度）。
                    PolygonSet innerE = OffsetPolysEx([contour], g, JoinKind.Round, Resolution);
                    List<List<C1.IntPoint>> outerE = paintedDiscs
                        ?? (ears is not null ? ToPaths(Ears(innerE, ears, (long)(wk - g - pf), convex: true))
                            : Clipper1Ops.ToPaths(OffsetExPolys(innerE, wk, JoinKind.Round, Resolution)));
                    area.AddRange(BoolEx(C1.ClipType.ctDifference, outerE, Clipper1Ops.ToPaths(innerE)));
                }

                if (inst.HasInner && holesRev.Count > 0)
                {
                    // 内孔：H 为翻成逆时针的孔，区 = ((H ⊖ g) − (H ⊖ (W + g))) ∩ H（斜接）；耳朵时 (H ⊖ g) 换成其凹角上半径 W − g − p 的耳朵。
                    float wIn = inst.Shape!.InnerWidthNm;
                    PolygonSet innerX = OffsetPolysEx(holesRev, -wIn - g, JoinKind.Miter, MiterLimit);
                    List<List<C1.IntPoint>> outerX = paintedDiscs
                        ?? (ears is not null ? ToPaths(Ears(OffsetPolysEx(holesRev, -g, JoinKind.Miter, MiterLimit), ears, (long)(wIn - g - pf), convex: false))
                            : Clipper1Ops.ToPaths(OffsetPolysEx(holesRev, -g, JoinKind.Miter, MiterLimit)));
                    PolygonSet ring = BoolExSet(C1.ClipType.ctDifference, outerX, Clipper1Ops.ToPaths(innerX));
                    area.AddRange(BoolEx(C1.ClipType.ctIntersection, Clipper1Ops.ToPaths(ring), holesRev));
                }

                if (!inst.HasInner)
                {
                    // 不出内孔 brim：H − (H ⊖ p)（斜接）：他件伸进孔里的 brim 离孔边至少一个线距。
                    noBrim.AddRange(BoolEx(C1.ClipType.ctDifference, holesRev, Clipper1Ops.ToPaths(OffsetPolysEx(holesRev, -pf, JoinKind.Miter, MiterLimit))));
                }

                if (!inst.HasOuter)
                {
                    // 不出外圈 brim：(外轮廓 ⊕ p，单条斜接偏置) − 孔。
                    noBrim.AddRange(BoolEx(C1.ClipType.ctDifference, Clipper1Ops.RawOffset([contour], pf, C1.JoinType.jtMiter, MiterLimit), holesRev));
                }
            }

            // 物体岛 = 轮廓 ⊕ 本物体的 g（圆角），并入不出 brim 区，也是孤立块判定的物体岛。
            PolygonSet objectIsland = inst.Outline.Count == 0 ? PolygonSet.Empty : OffsetExPolys(inst.Outline, g, JoinKind.Round, Resolution);
            AddAll(noBrim, objectIsland);
            islandPaths.AddRange(Clipper1Ops.ToPaths(objectIsland));
            areas[i] = area;
        }

        // 3：塔 / 支撑占地（各多留 δ），闭运算 (p, −p) 连通零散小块（斜接）；床外 30 mm 环带另加，不参与闭运算。
        List<List<C1.IntPoint>> blockedPaths = [];
        if (s.Blocked.Count > 0)
        {
            PolygonSet blocked = OffsetExPolys(s.Blocked, SeparationNm, JoinKind.Round, Resolution);
            AddAll(noBrim, blocked);
            blockedPaths = Clipper1Ops.ToPaths(blocked);
        }

        PolygonSet closed = noBrim.Count == 0 ? PolygonSet.Empty : Support.ClassicGeo.Offset2Ex(PolygonSet.CreateTrusted([.. noBrim], null), pf, -pf);
        List<List<C1.IntPoint>> noBrimPaths = Clipper1Ops.ToPaths(closed);

        // 床外环带按实例所用 brim 耗材的头取区域（Lix：各头 extruder_printable_area，未配置时为床）；同一多边形只算一次。
        var bands = new Dictionary<Point2[], List<List<C1.IntPoint>>>(ReferenceEqualityComparer.Instance);
        Func<FilamentId, Point2[]?>? bandBedOf = s.BandBedOf;
        Point2[]? sharedBed = s.Bed;
        List<List<C1.IntPoint>> BandOf(FilamentId f)
        {
            Point2[]? bed = bandBedOf?.Invoke(f) ?? sharedBed;
            if (bed is null)
            {
                return [];
            }

            if (!bands.TryGetValue(bed, out List<List<C1.IntPoint>>? paths))
            {
                List<List<C1.IntPoint>> bedPath = [Clipper1Ops.ToPath(bed)];
                PolygonSet band = BoolExSet(C1.ClipType.ctDifference, Clipper1Ops.Expand(bedPath, BedBandNm, C1.JoinType.jtRound, Resolution), bedPath);
                paths = band.Count > 0 ? Clipper1Ops.ToPaths(PolygonSet.CreateTrusted([band[0]], null)) : [];
                bands[bed] = paths;
            }

            return paths;
        }

        // 4：扣除不出 brim 区；他件轮廓另按 g + δ 扣除；塔 / 支撑占地 ⊕ δ 按原形再扣一次：
        // miter 闭运算在锐角处截角，⊕ p ⊖ p 后尖端比原形短，闭运算结果不含原占地，brim 会压上支撑首层尖端。
        var farOutlines = new List<List<C1.IntPoint>>[instances.Count];
        var farBoxes = new BoundingBox2[instances.Count];
        for (int j = 0; j < instances.Count; j++)
        {
            PolygonSet far = instances[j].Outline.Count == 0 ? PolygonSet.Empty
                : OffsetExPolys(instances[j].Outline, (instances[j].GapNm ?? s.GapNm) + SeparationNm, JoinKind.Round, Resolution);
            farOutlines[j] = Clipper1Ops.ToPaths(far);
            farBoxes[j] = BoxOf(far);
        }

        for (int i = 0; i < instances.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (areas[i].Count == 0)
            {
                continue;
            }

            PolygonSet raw = PolygonSet.CreateTrusted([.. areas[i]], null);
            var cut = new List<List<C1.IntPoint>>(noBrimPaths);
            cut.AddRange(blockedPaths);
            cut.AddRange(BandOf(instances[i].Filament));
            BoundingBox2 rb = BoxOf(raw);
            for (int j = 0; j < instances.Count; j++)
            {
                if (j != i && farOutlines[j].Count > 0 && BoxesMeet(rb, farBoxes[j]))
                {
                    cut.AddRange(farOutlines[j]);
                }
            }

            areas[i] = BoolEx(C1.ClipType.ctDifference, Clipper1Ops.ToPaths(raw), cut);
        }

        // 5：孤立块剔除——外扩 2p（圆角）后既不碰任何物体岛、也不碰本实例其他块、也不碰其他实例的块的块删去；按实例先后就地更新。
        float twoP = 2 * p; // 原版 scaled_spacing() * 2（整数）再转 float
        for (int i = 0; i < areas.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            List<Polygon> temp = areas[i];
            if (temp.Count == 0)
            {
                continue;
            }

            var others = new List<List<C1.IntPoint>>();
            for (int j = 0; j < areas.Length; j++)
            {
                if (j != i)
                {
                    AddPaths(others, areas[j]);
                }
            }

            var kept = new List<Polygon>(temp.Count);
            for (int a = 0; a < temp.Count; a++)
            {
                List<List<C1.IntPoint>> grown = Clipper1Ops.OffsetExRaw(PolygonSet.CreateTrusted([temp[a]], null), twoP, JoinKind.Round, MiterLimit, Resolution).Output;
                var mine = new List<List<C1.IntPoint>>();
                for (int b = 0; b < temp.Count; b++)
                {
                    if (b != a)
                    {
                        AddPaths(mine, [temp[b]]);
                    }
                }

                if (Meets(grown, islandPaths) || Meets(grown, mine) || Meets(grown, others))
                {
                    kept.Add(temp[a]);
                }
            }

            areas[i] = kept;
        }

        // 6：按实例 ID 先到先得扣除（combine_brims = 0）；先到的区按 δ 外扩后再扣。
        var claimed = new List<List<C1.IntPoint>>();
        for (int i = 0; i < areas.Length && !s.Combine; i++)
        {
            if (areas[i].Count == 0)
            {
                continue;
            }

            List<List<C1.IntPoint>> own = Clipper1Ops.ToPaths(PolygonSet.CreateTrusted([.. areas[i]], null));
            if (claimed.Count > 0)
            {
                areas[i] = BoolEx(C1.ClipType.ctDifference, own, claimed);
            }

            if (areas[i].Count > 0)
            {
                claimed.AddRange(Clipper1Ops.ToPaths(OffsetExPolys(PolygonSet.CreateTrusted([.. areas[i]], null), SeparationNm, JoinKind.Round, Resolution)));
            }
        }

        // 7–9：可打印区裁剪、出圈、归属断言。
        List<List<C1.IntPoint>>? printable = s.Bed is Point2[] b2
            ? Clipper1Ops.ToPaths(OffsetPolysEx([Clipper1Ops.ToPath(b2)], -(((s.LineWidthNm + 1) / 2) + SimplifyToleranceNm), JoinKind.Round, Resolution))
            : null;
        var result = new List<InstanceBrim>();
        var zones = new PolygonSet?[instances.Count];
        var clips = new Int128[instances.Count];
        for (int i = 0; i < instances.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (areas[i].Count == 0)
            {
                continue;
            }

            PolygonSet z = PolygonSet.CreateTrusted([.. areas[i]], null);
            Int128 clipped = 0;
            if (printable is not null)
            {
                PolygonSet c = BoolExSet(C1.ClipType.ctIntersection, Clipper1Ops.ToPaths(z), printable);
                clipped = Exact.Area2(z) - Exact.Area2(c);
                z = c;
            }

            if (z.Count > 0)
            {
                zones[i] = z;
                clips[i] = clipped;
            }
        }

        int[] group = s.Combine ? CombineGroups(zones, p) : [];
        var done = new bool[instances.Count];
        for (int i = 0; i < instances.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (zones[i] is not PolygonSet z || done[i])
            {
                continue;
            }

            Int128 clipped = clips[i];
            ObjectRef[]? members = null;
            if (s.Combine)
            {
                var idx = new List<int>();
                for (int j = i; j < instances.Count; j++)
                {
                    if (zones[j] is not null && group[j] == group[i])
                    {
                        idx.Add(j);
                    }
                }

                if (idx.Count > 1)
                {
                    // 合并：各实例 brim 区求并，再按 max(resolution, SCALED_EPSILON) 先外扩后内缩清理（圆角，弧容差 resolution），整块出圈。
                    var all = new List<List<C1.IntPoint>>();
                    members = new ObjectRef[idx.Count];
                    clipped = 0;
                    for (int k = 0; k < idx.Count; k++)
                    {
                        all.AddRange(Clipper1Ops.ToPaths(zones[idx[k]]!));
                        members[k] = instances[idx[k]].Owner;
                        clipped += clips[idx[k]];
                        done[idx[k]] = true;
                    }

                    float delta = (float)Math.Max(s.ResolutionNm, ScaledEpsilonNm);
                    PolygonSet union = UnionEx(all);
                    z = OffsetExPolys(OffsetExPolys(union, delta, JoinKind.Round, s.ResolutionNm), -delta, JoinKind.Round, s.ResolutionNm);
                    if (z.Count == 0)
                    {
                        continue;
                    }
                }
            }

            List<BrimLoop> loops = Loops(z, p, ct);
            if (loops.Count == 0)
            {
                continue;
            }

            AssertInside(loops, z, s.LineWidthNm, instances[i].Owner);
            PolygonSet zone = RegionOps.Union(RingInput.FromRings(RingsOf(z)), FillRule.NonZero, new RegionOptions { CancellationToken = ct }); // 计划里存规范形式（塔占地复查、裙边凸包用）
            result.Add(new InstanceBrim(instances[i].Owner, instances[i].Filament, zone, loops, clipped) { Members = members ?? [instances[i].Owner] });
        }

        return result;
    }

    /// <summary>
    /// 出圈〔Lix Brim.cpp tryExPolygonOffset、makeBrimInfillImpl〕：A = DP(Z) ⊖ 0.5p；每轮 A 按 0.0125 mm 做 Douglas–Peucker、记下全部环，
    /// 再 A ← DP(A ⊖ 1.3p) ⊕ 0.3p（均为 offset_ex，圆角），直到为空。记下的环按奇偶规则求并取孔洞树，同层按首点 chain_points 排序、由外向内展开（孔翻成逆时针）；
    /// 圈序即出线顺序。各圈都是闭合环，原版其后的 chain_polylines 等只作用于开放折线，不改变闭合圈。<see cref="BrimLoop.Parent"/> 为严格包含它的面积最小的一圈。
    /// </summary>
    internal static List<BrimLoop> Loops(PolygonSet zone, long p, CancellationToken ct)
    {
        float sp = p;
        var rings = new List<List<C1.IntPoint>>();
        PolygonSet a = OffsetExPolys(Dp(zone), -0.5f * sp, JoinKind.Round, Resolution);
        while (a.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            a = Dp(a);
            rings.AddRange(Clipper1Ops.ToPaths(a));
            a = OffsetExPolys(a, -1.3f * sp, JoinKind.Round, Resolution);
            a = OffsetExPolys(Dp(a), 0.3f * sp, JoinKind.Round, Resolution);
        }

        var ordered = new List<Point2[]>();
        if (rings.Count > 0)
        {
            Infill.NarrowSolid.OutsideIn(Clipper1Ops.UnionTree(rings, C1.PolyFillType.pftEvenOdd).Childs, ordered);
        }

        var area = new Int128[ordered.Count];
        for (int i = 0; i < ordered.Count; i++)
        {
            area[i] = Exact.Area2(ordered[i]);
        }

        var loops = new List<BrimLoop>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            int parent = -1;
            for (int j = 0; j < ordered.Count; j++)
            {
                if (j != i && area[j] > area[i] && (parent < 0 || area[j] < area[parent])
                    && Predicates.PointInRing(ordered[i][0], ordered[j], FillRule.NonZero) == Containment.Inside)
                {
                    parent = j;
                }
            }

            loops.Add(new BrimLoop(ordered[i], parent));
        }

        return loops;
    }

    /// <summary>构造断言：每圈的全部顶点都在归属实例的 brim 区 ⊕ w/2 之内，否则内部错误 70（廉价检查，不是事后认证）。</summary>
    private static void AssertInside(List<BrimLoop> loops, PolygonSet zone, long w, ObjectRef owner)
    {
        Point2[][] all = [.. RingsOf(OffsetExPolys(zone, (w + 1) / 2, JoinKind.Round, Resolution))];
        foreach (BrimLoop l in loops)
        {
            foreach (Point2 v in l.Points)
            {
                if (Predicates.PointInRings(v, all, FillRule.NonZero) == Containment.Outside)
                {
                    throw new PipelineFailureException("brim loop of object " + owner.ObjectIndex.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + " instance " + owner.Instance.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + " leaves its brim zone (S-BRIM-001 3.2.6)");
                }
            }
        }
    }

    private const double ScaledEpsilonNm = 100;

    /// <summary>
    /// 合并 brim 的分组（并查集）：实例 i、j（i &lt; j，按实例 ID 升序）的 brim 区，i 外扩两个线距（圆角，弧容差 SCALED_RESOLUTION）后与 j 相交即同组。
    /// 原版只在同一裙边组内合并；本引擎按全盘判（已知差异：逐物体裙边、两件 brim 相距在 (0, 2p] 而裙边间距更小时原版不合）。
    /// 返回每个实例的组号（没有 brim 区的实例组号无意义）。
    /// </summary>
    private static int[] CombineGroups(PolygonSet?[] zones, long p)
    {
        int n = zones.Length;
        int[] parent = new int[n];
        for (int i = 0; i < n; i++)
        {
            parent[i] = i;
        }

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        float contact = (float)(p * 2.0);
        for (int i = 0; i < n; i++)
        {
            if (zones[i] is not PolygonSet zi)
            {
                continue;
            }

            List<List<C1.IntPoint>> grown = Clipper1Ops.ToPaths(OffsetExPolys(zi, contact, JoinKind.Round, Resolution));
            for (int j = i + 1; j < n; j++)
            {
                if (zones[j] is PolygonSet zj && BoolExSet(C1.ClipType.ctIntersection, grown, Clipper1Ops.ToPaths(zj)).Count > 0)
                {
                    int a = Find(i), b = Find(j);
                    if (a != b)
                    {
                        parent[b] = a;
                    }
                }
            }
        }

        int[] g = new int[n];
        for (int i = 0; i < n; i++)
        {
            g[i] = Find(i);
        }

        return g;
    }

    /// <summary>原版 <c>offset_ex(ExPolygons, δ)</c>：逐个带孔多边形偏置后整体求并取孔洞树。</summary>
    private static PolygonSet OffsetExPolys(PolygonSet a, float delta, JoinKind join, double limit) =>
        a.Count == 0 ? PolygonSet.Empty : UnionEx(Clipper1Ops.OffsetExRaw(a, delta, join, limit, limit).Output);

    /// <summary>原版 <c>offset_ex(Polygons, δ)</c>：δ &gt; 0 单条偏置后求并取孔洞树，否则内缩取孔洞树。</summary>
    private static PolygonSet OffsetPolysEx(List<List<C1.IntPoint>> paths, float delta, JoinKind join, double limit)
    {
        if (paths.Count == 0)
        {
            return PolygonSet.Empty;
        }

        C1.JoinType jt = Clipper1Ops.Join(join);
        return delta > 0 ? UnionEx(Clipper1Ops.RawOffset(paths, delta, jt, limit)) : Clipper1Ops.FromTree(Clipper1Ops.ShrinkTree(paths, -delta, jt, limit));
    }

    /// <summary>原版 <c>diff_ex</c> / <c>intersection_ex</c>（clipper_do_polytree：路径表输出后再求并取孔洞树）的各多边形。</summary>
    private static List<Polygon> BoolEx(C1.ClipType op, List<List<C1.IntPoint>> subject, List<List<C1.IntPoint>> clip)
    {
        PolygonSet r = BoolExSet(op, subject, clip);
        var list = new List<Polygon>(r.Count);
        AddAll(list, r);
        return list;
    }

    private static PolygonSet BoolExSet(C1.ClipType op, List<List<C1.IntPoint>> subject, List<List<C1.IntPoint>> clip) =>
        subject.Count == 0 ? PolygonSet.Empty : UnionEx(Clipper1Ops.Boolean(op, subject, clip));

    private static PolygonSet UnionEx(List<List<C1.IntPoint>> paths) =>
        paths.Count == 0 ? PolygonSet.Empty
        : NativeClipper1.Enabled ? NativeClipper1.ExecuteToPolygons(C1.ClipType.ctUnion, C1.PolyFillType.pftNonZero, paths)
        : Clipper1Ops.FromTree(Clipper1Ops.UnionTree(paths).Childs);

    private static bool Meets(List<List<C1.IntPoint>> a, List<List<C1.IntPoint>> b) =>
        a.Count > 0 && b.Count > 0 && Clipper1Ops.Boolean(C1.ClipType.ctIntersection, a, b).Count > 0;

    /// <summary>原版 ExPolygon::douglas_peucker（各环闭合成折线做 Douglas–Peucker 再去掉末点）；不足 3 点的环对库运算不起作用，丢弃（外轮廓不足 3 点时整个多边形丢弃）。</summary>
    private static PolygonSet Dp(PolygonSet s)
    {
        var polygons = new List<Polygon>(s.Count);
        for (int q = 0; q < s.Count; q++)
        {
            Point2[]? outer = DpRing(s[q].Outer);
            if (outer is null)
            {
                continue;
            }

            var holes = new List<Point2[]>(s[q].HoleCount);
            for (int h = 0; h < s[q].HoleCount; h++)
            {
                if (DpRing(s[q].Hole(h)) is Point2[] hole)
                {
                    holes.Add(hole);
                }
            }

            polygons.Add(Polygon.CreateTrusted(outer, [.. holes]));
        }

        return polygons.Count == 0 ? PolygonSet.Empty : PolygonSet.CreateTrusted([.. polygons], null);
    }

    internal static Point2[]? DpRing(ReadOnlySpan<Point2> ring)
    {
        List<C1.IntPoint> closed = Clipper1Ops.ToPath(ring);
        closed.Add(closed[0]);
        List<C1.IntPoint> d = Clipper1Ops.DouglasPeucker(closed, Resolution);
        if (d.Count - 1 < 3)
        {
            return null;
        }

        var r = new Point2[d.Count - 1];
        for (int i = 0; i < r.Length; i++)
        {
            r[i] = new Point2(d[i].X, d[i].Y);
        }

        return r;
    }

    private static List<List<C1.IntPoint>> ReversedHoles(Polygon island)
    {
        var r = new List<List<C1.IntPoint>>(island.HoleCount);
        for (int h = 0; h < island.HoleCount; h++)
        {
            List<C1.IntPoint> ring = Clipper1Ops.ToPath(island.Hole(h));
            ring.Reverse();
            r.Add(ring);
        }

        return r;
    }

    private static List<List<C1.IntPoint>> ToPaths(List<Point2[]> rings)
    {
        var r = new List<List<C1.IntPoint>>(rings.Count);
        foreach (Point2[] ring in rings)
        {
            r.Add(Clipper1Ops.ToPath(ring));
        }

        return r;
    }

    private static void AddAll(List<Polygon> dst, PolygonSet src)
    {
        for (int q = 0; q < src.Count; q++)
        {
            dst.Add(src[q]);
        }
    }

    private static void AddPaths(List<List<C1.IntPoint>> dst, List<Polygon> src)
    {
        foreach (Polygon poly in src)
        {
            foreach (Point2[] ring in poly.Rings())
            {
                dst.Add(Clipper1Ops.ToPath(ring));
            }
        }
    }

    private static List<Point2[]> RingsOf(PolygonSet a)
    {
        var r = new List<Point2[]>();
        for (int q = 0; q < a.Count; q++)
        {
            r.AddRange(a[q].Rings());
        }

        return r;
    }

    private static bool BoxesMeet(BoundingBox2 a, BoundingBox2 b) =>
        !a.IsEmpty && !b.IsEmpty && a.Min.X <= b.Max.X && b.Min.X <= a.Max.X && a.Min.Y <= b.Max.Y && b.Min.Y <= a.Max.Y;

    private static BoundingBox2 BoxOf(PolygonSet set)
    {
        BoundingBox2 b = BoundingBox2.Empty;
        for (int q = 0; q < set.Count; q++)
        {
            foreach (Point2 v in set[q].Outer)
            {
                b = b.Include(v);
            }
        }

        return b;
    }

    /// <summary>
    /// 耳朵〔Lix Brim.cpp make_brim_ears_auto；Polygon.cpp convex_points / concave_points〕：<paramref name="from"/> 各外轮廓
    /// 按 <c>brim_ears_detection_length</c> 闭合做 Douglas–Peucker（抽稀后多于 4 点才用），逐顶点取进入向量 v1 与离开向量 v2，凸角 v1 × v2 &gt; 0（凹角 &lt; 0），
    /// 阈值 θ = (180 − <c>brim_ears_max_angle</c>)·π/180 大于 10⁻⁴ 时另要求 v̂1 · v̂2 &lt; cos(θ 的下一个双精度)；每个选中顶点放一个半径 <paramref name="size"/> 的正 24 边形（坐标四舍五入）。
    /// </summary>
    /// <summary>手绘耳朵的正 24 边形〔Lix Brim.cpp〕。半径不大于 0 的点给出退化多边形，由布尔运算消去。</summary>
    private static List<Point2[]> PaintedDiscs(IReadOnlyList<PaintedEar> ears)
    {
        var discs = new List<Point2[]>(ears.Count);
        foreach (PaintedEar e in ears)
        {
            var disc = new Point2[EarSides];
            for (int i = 0; i < EarSides; i++)
            {
                double angle = 2.0 * Math.PI * i / EarSides;
                disc[i] = new Point2(
                    MedialAxisGeometry.RoundHalfAway(e.RadiusNm * Math.Cos(angle)) + e.Center.X,
                    MedialAxisGeometry.RoundHalfAway(e.RadiusNm * Math.Sin(angle)) + e.Center.Y);
            }

            discs.Add(disc);
        }

        return discs;
    }

    private static List<Point2[]> Ears(PolygonSet from, BrimEars ears, long size, bool convex)
    {
        var discs = new List<Point2[]>();
        if (size <= 0)
        {
            return discs;
        }

        double threshold = (180 - ears.MaxAngleDeg) * Math.PI / 180.0;
        bool byAngle = threshold > 1e-4;
        double cosThreshold = Math.Cos(Math.BitIncrement(threshold));
        var round = new Point2[EarSides];
        for (int i = 0; i < EarSides; i++)
        {
            double angle = 2.0 * Math.PI * i / EarSides;
            round[i] = new Point2(MedialAxisGeometry.RoundHalfAway(size * Math.Cos(angle)), MedialAxisGeometry.RoundHalfAway(size * Math.Sin(angle)));
        }

        for (int q = 0; q < from.Count; q++)
        {
            Point2[] pts = from[q].Outer.ToArray();
            if (ears.DetectionNm > 0)
            {
                Point2[] d = Paths.PathSimplification.Open([.. pts, pts[0]], ears.DetectionNm);
                if (d.Length > 4)
                {
                    pts = d[..^1];
                }
            }

            if (pts.Length < 2)
            {
                continue;
            }

            Point2 p1 = pts[^1];
            double v1x = p1.X - pts[^2].X, v1y = p1.Y - pts[^2].Y;
            foreach (Point2 p2 in pts)
            {
                double v2x = p2.X - p1.X, v2y = p2.Y - p1.Y;
                double cross = (v1x * v2y) - (v1y * v2x);
                bool pick = convex ? cross > 0 : cross < 0;
                if (pick && byAngle)
                {
                    double n1 = Math.Sqrt((v1x * v1x) + (v1y * v1y)), n2 = Math.Sqrt((v2x * v2x) + (v2y * v2y));
                    pick = ((v1x / n1) * (v2x / n2)) + ((v1y / n1) * (v2y / n2)) < cosThreshold;
                }

                if (pick)
                {
                    var disc = new Point2[EarSides];
                    for (int i = 0; i < EarSides; i++)
                    {
                        disc[i] = new Point2(round[i].X + p1.X, round[i].Y + p1.Y);
                    }

                    discs.Add(disc);
                }

                (v1x, v1y, p1) = (v2x, v2y, p2);
            }
        }

        return discs;
    }

}
