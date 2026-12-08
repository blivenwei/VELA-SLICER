using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Support;

namespace SlicerNet.Core.Slicing.Paint;

/// <summary>顶底分割用的一个打印区域（原版 <c>PrintObject::printing_region</c>）：外墙耗材号（1 起）、外墙线宽（mm，已解析）、顶 / 底颜色穿透层数（原值，未钳）、外墙耗材的补缝速度是否 &gt; 0。</summary>
internal readonly record struct PaintRegionStat(int OuterWallFilament, double OuterWallWidthMm, int TopPenetration, int BottomPenetration, bool GapFill);

/// <summary>
/// 成段颜色（按头层高，层合并倍数 n &gt; 1）的顶底输入〔Lix 3bd21e04 <c>MultiMaterialSegmentation.cpp</c> <c>painted_colour_layer_height_multipliers</c>〕：
/// <see cref="Multiples"/> 下标 = 状态（0 为底色恒 1），至少一个 &gt; 1（全 1 时调用方传 null）；<see cref="RowTopNm"/> / <see cref="RowBottomNm"/> 为各层上下边界
/// （与切片高度同一内部坐标）；<see cref="Side"/> 为宽度裁切之后的侧面分割；<see cref="MaxWidthNm"/> 为 <c>mmu_segmented_region_max_width</c>（开互锁梁时原版取 0，本引擎互锁梁 + 涂色事先判不支持）。
/// </summary>
internal sealed record PaintPitch(int[] Multiples, IReadOnlyList<long> RowTopNm, IReadOnlyList<long> RowBottomNm, PaintSideLayer[] Side, long MaxWidthNm);

/// <summary>
/// 顶面、底面的涂色投影与按穿透层数向内的壳〔Lix 3bd21e04：<c>MultiMaterialSegmentation.cpp</c> <c>segmentation_top_and_bottom_layers</c>〕。只读行为，结构自写。
/// 成段颜色（n &gt; 1）照 Lix：壳深 max(穿透层数, 2n − 1)、斜面条带、投影不开运算、壳行等距外轮廓内缩、跨段丝带、合并后按外墙开运算。
/// 投影照原版：各零件各状态的严格面片（<see cref="PaintStrict"/>）按层间平板切线串环（<see cref="PaintSlabs"/>），串不成环的部分丢弃。
/// </summary>
internal static class PaintTopBottom
{
    private const double MinArea = 1e10;
    private const float FlowHeightFactor = (float)(1.0 - (0.25 * Math.PI)); // Flow::rounded_rectangle_extrusion_spacing
    private const float ScaledEpsilon = 100f; // SCALED_EPSILON
    private const double EpsilonMm = 1e-4; // EPSILON

    /// <summary>
    /// 计算各状态各层的顶底区域，结果按 [状态][层]，可直接作 <see cref="PaintCut.Merge"/> 的顶底参数。<paramref name="sliceZ"/> 为各层切片高度（nm），
    /// <paramref name="inputs"/> 为侧面分割用的层轮廓，<paramref name="volumes"/> 为各模型零件的严格面片（含状态 0，按零件次序）。
    /// 外墙间距 ≤ 0 的区域由调用方事先拦下（原版抛 <c>FlowErrorNegativeSpacing</c>）。
    /// </summary>
    public static PolygonSet[][] Compute(
        IReadOnlyList<long> sliceZ,
        IReadOnlyList<double> layerHeightMm,
        IReadOnlyList<PolygonSet> inputs,
        IReadOnlyList<PaintSurface> volumes,
        int states,
        IReadOnlyList<PaintRegionStat> regions,
        int maxParallel,
        CancellationToken ct,
        PaintPitch? pitch = null)
    {
        ArgumentNullException.ThrowIfNull(sliceZ);
        ArgumentNullException.ThrowIfNull(layerHeightMm);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(volumes);
        ArgumentNullException.ThrowIfNull(regions);
        int n = sliceZ.Count;
        var options = new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct };

        // 1. 各零件各状态的严格面片按平板投影成环，各零件的环依次追加
        List<Point2[]>?[][] topRings = NewGrid<List<Point2[]>>(states, n);
        List<Point2[]>?[][] bottomRings = NewGrid<List<Point2[]>>(states, n);
        // 各（零件，状态）彼此独立，并行投影；结果按零件次序、状态次序追加，与逐个投影逐字节相同。
        var jobs = new List<(PaintSurface Volume, int State)>();
        foreach (PaintSurface v in volumes)
        {
            for (int s = 0; s < states && s < v.TrianglesByState.Length; s++)
            {
                if (v.TrianglesByState[s].Length > 0)
                {
                    jobs.Add((v, s));
                }
            }
        }

        var sliced = new (List<Point2[]>?[] Top, List<Point2[]>?[] Bottom)[jobs.Count];
        Parallel.For(0, jobs.Count, options, j =>
        {
            (PaintSurface v, int s) = jobs[j];
            sliced[j] = PaintSlabs.Slice(v.Vertices, v.TrianglesByState[s], v.Mirrored, sliceZ, maxParallel, ct);
        });

        for (int j = 0; j < jobs.Count; j++)
        {
            int s = jobs[j].State;
            Append(topRings[s], sliced[j].Top);
            Append(bottomRings[s], sliced[j].Bottom);
            sliced[j] = default;
        }

        // 1b. 成段颜色：各层涂色朝上 / 朝下三角形的足迹，再取各层露出的顶（底）与足迹之交，即斜面在该层的条带
        PolygonSet[]?[] stripTop = new PolygonSet[]?[states], stripBottom = new PolygonSet[]?[states];
        if (pitch is not null)
        {
            FaceStrips(pitch, volumes, inputs, states, stripTop, stripBottom, options, ct);
        }

        // 2. 逐环去小块，再去掉被上一层（下一层）挡住的部分，求并
        var top = new PolygonSet[states][];
        var bottom = new PolygonSet[states][];
        for (int s = 0; s < states; s++)
        {
            top[s] = new PolygonSet[n];
            bottom[s] = new PolygonSet[n];
        }

        // 按（层，状态，顶 / 底）为一项逐项动态取：各项只写自己的格子；猫头鹰第 0 层一层就有两个数秒的底面。
        PaintParallel.For(n * states * 2, options, k =>
        {
            (int i, int s, bool isTop) = Item(k, states);
            // 各项只读自己的环表，用完即放（与侧面分割同时做时不让全部环表留到循环结束）。
            if (isTop)
            {
                top[s][i] = Raw(topRings[s][i], i + 1 < n ? inputs[i + 1] : null, stripTop[s]?[i]);
                topRings[s][i] = null;
            }
            else
            {
                bottom[s][i] = Raw(bottomRings[s][i], i > 0 ? inputs[i - 1] : null, stripBottom[s]?[i]);
                bottomRings[s][i] = null;
            }
        });

        // 3. 每层每色：投影面开运算去窄条后记为面；再按穿透层数向内逐层收缩，记为壳
        List<PolygonSet>[][] faceTop = NewLists(states, n);
        List<PolygonSet>[][] faceBottom = NewLists(states, n);
        List<PolygonSet>[][] shellTop = NewLists(states, n);
        List<PolygonSet>[][] shellBottom = NewLists(states, n);
        // 同上按（层，状态，顶 / 底）为一项：面只由本项写 faceTop[s][i] / faceBottom[s][i]；壳行要写到别层，先加锁记下（来源层，行），
        // 全部项完成后按来源层升序排进各层的壳表——次序固定，与完成先后无关。
        var rowsTop = new List<(int From, PolygonSet Row)>?[states][];
        var rowsBottom = new List<(int From, PolygonSet Row)>?[states][];
        for (int s = 0; s < states; s++)
        {
            rowsTop[s] = new List<(int From, PolygonSet Row)>?[n];
            rowsBottom[s] = new List<(int From, PolygonSet Row)>?[n];
        }

        PaintParallel.For(n * states * 2, options, k =>
        {
            ct.ThrowIfCancellationRequested();
            (int i, int s, bool isTop) = Item(k, states);
            PolygonSet raw = isTop ? top[s][i] : bottom[s][i];
            if (raw.Count == 0)
            {
                return;
            }

            Stat stat = StatOf(regions, s, (float)layerHeightMm[i], pitch?.Multiples);
            if (isTop)
            {
                Shell(raw, i, -1, stat.Top, stat, inputs, top[s], faceTop[s], rowsTop[s], ct);
            }
            else
            {
                Shell(raw, i, 1, stat.Bottom, stat, inputs, bottom[s], faceBottom[s], rowsBottom[s], ct);
            }
        });

        for (int s = 0; s < states; s++)
        {
            for (int i = 0; i < n; i++)
            {
                AppendByOrigin(shellTop[s][i], rowsTop[s][i]);
                AppendByOrigin(shellBottom[s][i], rowsBottom[s][i]);
            }
        }

        // 3b. 成段颜色的跨段丝带
        if (pitch is not null && pitch.MaxWidthNm > 0)
        {
            Ribbons(pitch, regions, inputs, top, bottom, states, shellTop, shellBottom, options, ct);
        }

        // 4. 每层合并：面并起来；壳去掉全部颜色的面后并入；颜色 1 起依次减去前面颜色，颜色 0 减去全部涂色
        var output = new PolygonSet[states][];
        for (int s = 0; s < states; s++)
        {
            output[s] = new PolygonSet[n];
        }

        // 各状态之间有先后（颜色 1 起依次减去前面的颜色），仍按层为一项，逐项动态取。
        PaintParallel.For(n, options, i =>
        {
            ct.ThrowIfCancellationRequested();
            var faces = new PolygonSet[states];
            for (int s = 0; s < states; s++)
            {
                var parts = new List<PolygonSet>(faceBottom[s][i]);
                parts.AddRange(faceTop[s][i]);
                faces[s] = parts.Count == 0 ? PolygonSet.Empty : ClassicGeo.UnionEx([.. parts]);
            }

            PolygonSet painted = ClassicGeo.UnionEx(faces);
            var merged = new PolygonSet[states];
            for (int s = 0; s < states; s++)
            {
                PolygonSet topArea = ShellArea(shellTop[s][i], painted);
                PolygonSet bottomArea = ShellArea(shellBottom[s][i], painted);
                merged[s] = topArea.Count == 0 && bottomArea.Count == 0 ? faces[s] : ClassicGeo.UnionEx(faces[s], topArea, bottomArea);

                // 成段颜色的投影保留原样，在此对并集去细条：窄于本色一道外墙的去掉（经典墙生成不出、段也提交不了），
                // 最大宽度 ≥ 外墙线宽时按半个外墙线宽开运算，否则按小区域阈值
                if (pitch is not null && s > 0 && merged[s].Count > 0)
                {
                    Stat stat = StatOf(regions, s, (float)layerHeightMm[i], pitch.Multiples);
                    if (stat.Pitch)
                    {
                        float r = pitch.MaxWidthNm <= 0 || (float)pitch.MaxWidthNm + ScaledEpsilon >= stat.Width ? 0.5f * stat.Width : stat.Threshold;
                        merged[s] = ClassicGeo.Offset2Ex(merged[s], -r, r);
                    }
                }
            }

            var taken = new List<PolygonSet>();
            for (int s = 1; s < states; s++)
            {
                if (taken.Count > 0 && merged[s].Count > 0)
                {
                    merged[s] = ClassicGeo.DifferenceEx(merged[s], ClassicGeo.UnionEx([.. taken]));
                }

                if (merged[s].Count > 0)
                {
                    taken.Add(merged[s]);
                }
            }

            if (taken.Count > 0 && merged[0].Count > 0)
            {
                merged[0] = ClassicGeo.DifferenceEx(merged[0], ClassicGeo.UnionEx([.. taken]));
            }

            for (int s = 0; s < states; s++)
            {
                output[s][i] = merged[s];
            }
        });

        return output;
    }

    private static (int Layer, int State, bool Top) Item(int k, int states) => (k / (2 * states), k / 2 % states, k % 2 == 0);

    private static void Append(List<Point2[]>?[] into, List<Point2[]>?[] from)
    {
        for (int i = 0; i < into.Length; i++)
        {
            if (from[i] is { } l)
            {
                (into[i] ??= []).AddRange(l);
            }
        }
    }

    /// <summary>
    /// 一层一色的投影：去掉面积 &lt; 0.01 mm² 的环，减去挡住它的相邻层轮廓，求并（非零环绕）。
    /// <paramref name="strip"/> 为成段颜色的斜面条带（去小块之后、去遮挡之前追加）。
    /// </summary>
    private static PolygonSet Raw(List<Point2[]>? rings, PolygonSet? cover, PolygonSet? strip = null)
    {
        if (strip is { Count: > 0 })
        {
            PolygonSet slab = rings is null ? PolygonSet.Empty : Raw(rings, null);
            PolygonSet joined = slab.Count == 0 ? ClassicGeo.UnionEx(strip) : ClassicGeo.UnionEx(slab, strip);
            return joined.Count > 0 && cover is { Count: > 0 } ? ClassicGeo.DifferenceEx(joined, cover) : joined;
        }

        if (rings is null)
        {
            return PolygonSet.Empty;
        }

        var kept = new List<Point2[]>(rings.Count);
        foreach (Point2[] r in rings)
        {
            if (Math.Abs(ClassicGeo.RingArea(r)) >= MinArea)
            {
                kept.Add(r);
            }
        }

        if (kept.Count == 0)
        {
            return PolygonSet.Empty;
        }

        PolygonSet set = ClassicGeo.UnionRingsEx(kept);
        return set.Count > 0 && cover is { Count: > 0 } ? ClassicGeo.DifferenceEx(set, cover) : set;
    }

    /// <summary>
    /// 一层一色一面：开运算后记为面；再向内（顶面向下、底面向上）逐层：偏移量每层减（间距 + 线宽），层轮廓逐层取交，
    /// 面 ∩ 偏移后的轮廓开运算记为该层的壳，为空即停。顶面往下只到第 1 层（不含第 0 层），底面往上到最高层；共穿透层数 − 1 层。
    /// 成段颜色（<see cref="Stat.Pitch"/>）：投影不开运算；轮廓从面的下一层（底面为上一层）起取交；偏移只减一次（竖直壳壁）；
    /// 壳行按 <see cref="PitchShellRow"/>，<paramref name="raw"/> 为本色各层的投影（自身面条带 <c>own_face</c> 取其中面与壳行之间的层）。
    /// </summary>
    private static void Shell(PolygonSet raw, int layer, int step, int penetration, Stat stat, IReadOnlyList<PolygonSet> inputs, PolygonSet[] rawByLayer, List<PolygonSet>[] faces,
        List<(int From, PolygonSet Row)>?[] shells, CancellationToken ct)
    {
        PolygonSet face = stat.Pitch ? raw : ClassicGeo.Offset2Ex(raw, -stat.Threshold, stat.Threshold);
        if (face.Count == 0)
        {
            return;
        }

        faces[layer].Add(face);
        float offset = 0f;
        int from = layer;
        if (stat.Pitch && layer + step >= 0 && layer + step < inputs.Count)
        {
            from = layer + step; // 顶面取 layer − 1、底面取 layer + 1
        }

        PolygonSet trimmed = inputs[from];
        List<PolygonSet>? ownFace = stat.Pitch ? [] : null;
        int end = step < 0 ? Math.Max(layer - penetration, 0) : Math.Min(layer + penetration, inputs.Count);
        for (int k = layer + step; step < 0 ? k > end : k < end; k += step)
        {
            ct.ThrowIfCancellationRequested();
            if (ownFace is not null && rawByLayer[k].Count > 0)
            {
                ownFace.Add(rawByLayer[k]);
            }

            if (!stat.Pitch || offset == 0f)
            {
                offset -= stat.Spacing + stat.Width; // 成段颜色各壳行同一内缩
            }

            trimmed = ClassicGeo.IntersectEx(trimmed, inputs[k]);
            PolygonSet row = ownFace is not null
                ? PitchShellRow(face, trimmed, offset, stat.Width, ownFace)
                : ClassicGeo.Offset2Ex(ClassicGeo.IntersectEx(face, ClassicGeo.OffsetEx(trimmed, offset)), -stat.Threshold, stat.Threshold);
            if (row.Count == 0)
            {
                break;
            }

            lock (shells)
            {
                (shells[k] ??= []).Add((layer, row));
            }
        }
    }

    /// <summary>
    /// 成段颜色的一行壳〔Lix 3bd21e04 <c>MultiMaterialSegmentation.cpp</c> <c>pitch_shell_row</c>〕：面 ∩ 内缩后的轮廓；内缩只从外轮廓
    /// （<see cref="InsetContoursOnly"/>），本色自身面条带外扩同量后与轮廓之交并入。为空时内缩逐次减半，直到半个外墙线宽或 ε；仍为空取面 ∩ 轮廓。
    /// </summary>
    private static PolygonSet PitchShellRow(PolygonSet face, PolygonSet trimmed, float offset, float width, List<PolygonSet> ownFace)
    {
        PolygonSet? own = ownFace.Count == 0 ? null : ClassicGeo.UnionEx([.. ownFace]);
        PolygonSet Inset(float off)
        {
            PolygonSet inset = InsetContoursOnly(trimmed, off);
            if (own is not null)
            {
                return ClassicGeo.UnionEx(inset, ClassicGeo.IntersectEx(ClassicGeo.OffsetEx(own, -off), trimmed));
            }

            return ClassicGeo.UnionEx(inset);
        }

        PolygonSet row = ClassicGeo.IntersectEx(face, Inset(offset));
        for (float relaxed = offset * 0.5f; row.Count == 0 && relaxed <= -0.5f * width && relaxed < -ScaledEpsilon; relaxed *= 0.5f)
        {
            row = ClassicGeo.IntersectEx(face, Inset(relaxed));
        }

        return row.Count == 0 ? ClassicGeo.IntersectEx(face, trimmed) : row;
    }

    /// <summary>只从外轮廓内缩（<c>inset_contours_only</c>）：每块的外环单独 <c>offset_ex</c>，再减去该块的孔（孔沿保留），最后求并。</summary>
    private static PolygonSet InsetContoursOnly(PolygonSet set, float offset)
    {
        var parts = new List<PolygonSet>(set.Count);
        for (int p = 0; p < set.Count; p++)
        {
            Polygon poly = set[p];
            PolygonSet shrunk = ClassicGeo.OffsetEx(PolygonSet.Create([(poly.Outer.ToArray(), Array.Empty<Point2[]>())]), offset);
            if (poly.HoleCount > 0 && shrunk.Count > 0)
            {
                var holes = new List<Point2[]>(poly.HoleCount);
                for (int h = 0; h < poly.HoleCount; h++)
                {
                    holes.Add(poly.Hole(h).ToArray());
                }

                shrunk = ClassicGeo.DifferenceEx(shrunk, holes);
            }

            parts.Add(shrunk);
        }

        return ClassicGeo.UnionEx([.. parts]);
    }

    /// <summary>
    /// 成段颜色的斜面条带：各零件本色的严格面片中，|法向 z| ≥ 0.05·|法向| 的三角形按 xy 投影（截成整数 nm，绕向转成逆时针）记到其 z 范围碰到的每一层；
    /// 朝上的记顶、朝下的记底。每层：露出的顶 = 本层轮廓 − 上一层轮廓（最高层取本层轮廓），与朝上足迹之交为顶条带；底同理（与下一层）。
    /// 朝向按放置后顶点的法向再乘镜像符号判定（与 <see cref="PaintSlabs"/> 一致；Lix 此处用变换后顶点的叉积、未计镜像）。
    /// </summary>
    private static void FaceStrips(PaintPitch pitch, IReadOnlyList<PaintSurface> volumes, IReadOnlyList<PolygonSet> inputs, int states, PolygonSet[]?[] stripTop, PolygonSet[]?[] stripBottom,
        ParallelOptions options, CancellationToken ct)
    {
        int n = inputs.Count;
        IReadOnlyList<long> rowTop = pitch.RowTopNm, rowBottom = pitch.RowBottomNm;
        for (int s = 1; s < states; s++)
        {
            if (s >= pitch.Multiples.Length || pitch.Multiples[s] <= 1)
            {
                continue;
            }

            List<Point2[]>[]? up = null, down = null;
            foreach (PaintSurface v in volumes)
            {
                if (s >= v.TrianglesByState.Length || v.TrianglesByState[s].Length == 0)
                {
                    continue;
                }

                if (up is null)
                {
                    up = new List<Point2[]>[n];
                    down = new List<Point2[]>[n];
                    for (int i = 0; i < n; i++)
                    {
                        up[i] = [];
                        down![i] = [];
                    }
                }

                int[] tri = v.TrianglesByState[s];
                for (int f = 0; f + 2 < tri.Length; f += 3)
                {
                    ct.ThrowIfCancellationRequested();
                    PaintVertex a = v.Vertices[tri[f]], b = v.Vertices[tri[f + 1]], c = v.Vertices[tri[f + 2]];
                    double ux = b.X - a.X, uy = b.Y - a.Y, uz = b.Z - a.Z, wx = c.X - a.X, wy = c.Y - a.Y, wz = c.Z - a.Z;
                    double nx = (uy * wz) - (uz * wy), ny = (uz * wx) - (ux * wz), nz = (ux * wy) - (uy * wx);
                    double len = Math.Sqrt((nx * nx) + (ny * ny) + (nz * nz));
                    if (len <= 0 || Math.Abs(nz) < 0.05 * len)
                    {
                        continue; // 竖直或退化：没有足迹
                    }

                    double zmin = Math.Min(a.Z, Math.Min(b.Z, c.Z)), zmax = Math.Max(a.Z, Math.Max(b.Z, c.Z));
                    Point2[] ring = nz < 0
                        ? [new Point2((long)c.X, (long)c.Y), new Point2((long)b.X, (long)b.Y), new Point2((long)a.X, (long)a.Y)]
                        : [new Point2((long)a.X, (long)a.Y), new Point2((long)b.X, (long)b.Y), new Point2((long)c.X, (long)c.Y)];
                    bool facesUp = nz > 0; // 照原版按变换后顶点的叉积定朝向，不看镜像
                    List<Point2[]>[] dst = facesUp ? up : down!;
                    int r = LowerBound(rowTop, zmin);
                    for (; r < n && rowBottom[r] <= zmax; r++)
                    {
                        dst[r].Add(ring);
                    }
                }
            }

            if (up is null)
            {
                continue;
            }

            var st = new PolygonSet[n];
            var sb = new PolygonSet[n];
            List<Point2[]>[] faceUp = up, faceDown = down!;
            Parallel.For(0, n, options, i =>
            {
                st[i] = PolygonSet.Empty;
                sb[i] = PolygonSet.Empty;
                if (faceUp[i].Count > 0)
                {
                    PolygonSet exposed = i + 1 < n ? ClassicGeo.DifferenceEx(inputs[i], inputs[i + 1]) : inputs[i];
                    if (exposed.Count > 0)
                    {
                        st[i] = ClassicGeo.IntersectEx(exposed, faceUp[i]);
                    }
                }

                if (faceDown[i].Count > 0)
                {
                    PolygonSet exposed = i > 0 ? ClassicGeo.DifferenceEx(inputs[i], inputs[i - 1]) : inputs[i];
                    if (exposed.Count > 0)
                    {
                        sb[i] = ClassicGeo.IntersectEx(exposed, faceDown[i]);
                    }
                }
            });

            stripTop[s] = st;
            stripBottom[s] = sb;
        }
    }

    private static int LowerBound(IReadOnlyList<long> rowTop, double z)
    {
        int lo = 0, hi = rowTop.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (rowTop[mid] < z)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    /// <summary>
    /// 成段颜色的跨段丝带〔Lix 3bd21e04 <c>MultiMaterialSegmentation.cpp</c>〕：最大宽度 &gt; 0 且本色外墙能放进裁切带（最大宽度 + ε ≥ 本色最宽外墙）时，
    /// 本色自身面下：第 t 层本色裁切后的侧面区域中离该层面不超过最大宽度的部分，再取本层轮廓之交、减去本层其他倍数颜色（同倍数的共用段梯，可重叠）的侧面区域，
    /// 记为本层的壳；朝上的面取 t = i + 1 … i + n − 1，朝下的取 t = i − n + 1 … i − 1。
    /// </summary>
    private static void Ribbons(PaintPitch pitch, IReadOnlyList<PaintRegionStat> regions, IReadOnlyList<PolygonSet> inputs, PolygonSet[][] top, PolygonSet[][] bottom, int states,
        List<PolygonSet>[][] shellTop, List<PolygonSet>[][] shellBottom, ParallelOptions options, CancellationToken ct)
    {
        int count = inputs.Count;
        if (pitch.Side.Length == 0)
        {
            return;
        }

        float reach = pitch.MaxWidthNm;
        float maxWidthMm = (float)(pitch.MaxWidthNm / 1e6);
        int[] mult = pitch.Multiples;
        int MultOf(int s) => s < mult.Length ? mult[s] : 1;
        PolygonSet SideOf(int layer, int s) => pitch.Side[layer].Regions is { } r && s < r.Length ? r[s] : PolygonSet.Empty;
        for (int c = 1; c < states; c++)
        {
            int n = MultOf(c);
            if (n <= 1 || maxWidthMm + EpsilonMm < ColourOuterWallWidth(regions, c))
            {
                continue;
            }

            PolygonSet[] up = top[c], down = bottom[c];
            if (Array.TrueForAll(up, x => x.Count == 0) && Array.TrueForAll(down, x => x.Count == 0))
            {
                continue;
            }

            var others = new List<int>();
            for (int o = 1; o < states; o++)
            {
                if (o != c && MultOf(o) != n)
                {
                    others.Add(o);
                }
            }

            int color = c;
            Parallel.For(0, count, options, i =>
            {
                ct.ThrowIfCancellationRequested();
                PolygonSet RibbonUnder(PolygonSet[] faces, int t)
                {
                    PolygonSet side = SideOf(t, color);
                    if (faces[t].Count == 0 || side.Count == 0)
                    {
                        return PolygonSet.Empty;
                    }

                    PolygonSet under = ClassicGeo.IntersectEx(ClassicGeo.IntersectEx(side, ClassicGeo.OffsetEx(ClassicGeo.UnionEx(faces[t]), reach)), inputs[i]);
                    foreach (int o in others)
                    {
                        PolygonSet other = SideOf(i, o);
                        if (under.Count > 0 && other.Count > 0)
                        {
                            under = ClassicGeo.DifferenceEx(under, other);
                        }
                    }

                    return under;
                }

                for (int t = i + 1; t < Math.Min(i + n, count); t++)
                {
                    if (RibbonUnder(up, t) is { Count: > 0 } under)
                    {
                        shellTop[color][i].Add(under);
                    }
                }

                for (int t = i + 1 > n ? i + 1 - n : 0; t < i; t++)
                {
                    if (RibbonUnder(down, t) is { Count: > 0 } under)
                    {
                        shellBottom[color][i].Add(under);
                    }
                }
            });
        }
    }

    private static double ColourOuterWallWidth(IReadOnlyList<PaintRegionStat> regions, int color)
    {
        double width = 0;
        foreach (PaintRegionStat r in regions)
        {
            if (r.OuterWallFilament == color)
            {
                width = Math.Max(width, r.OuterWallWidthMm);
            }
        }

        return width;
    }

    private static PolygonSet ShellArea(List<PolygonSet> rows, PolygonSet painted)
    {
        if (rows.Count == 0)
        {
            return PolygonSet.Empty;
        }

        PolygonSet area = ClassicGeo.UnionEx([.. rows]);
        return painted.Count > 0 ? ClassicGeo.DifferenceEx(area, painted) : area;
    }

    private readonly record struct Stat(float Width, float Spacing, float Threshold, int Top, int Bottom, bool Pitch = false);

    /// <summary>
    /// 〔<c>layer_color_stat</c>〕：颜色 0 取全部区域，颜色 c 取外墙耗材为 c 的区域；线宽、穿透层数（钳到 ≥ 1）取最大，
    /// 间距与开运算阈值取最后一个区域的（照原版逐个覆盖）。阈值：补缝开时 0.5·线宽，否则线宽 + 0.7·间距，再取一半。没有区域时全为 0（只记面不做壳）。
    /// 成段颜色（<paramref name="multiples"/> 中 n &gt; 1、颜色 &gt; 0、有区域且线宽 &gt; 0）：穿透层数取 max(原值, 2n − 1)，记 <see cref="Stat.Pitch"/>。
    /// </summary>
    private static Stat StatOf(IReadOnlyList<PaintRegionStat> regions, int color, float layerHeight, int[]? multiples = null)
    {
        float width = 0f, spacing = 0f, threshold = 0f;
        int top = 0, bottom = 0;
        foreach (PaintRegionStat r in regions)
        {
            if (color != 0 && r.OuterWallFilament != color)
            {
                continue;
            }

            float w = (float)r.OuterWallWidthMm;
            width = Math.Max(width, w);
            top = Math.Max(top, Math.Max(1, r.TopPenetration));
            bottom = Math.Max(bottom, Math.Max(1, r.BottomPenetration));
            float sp = w - (layerHeight * FlowHeightFactor);
            if (sp <= 0f)
            {
                throw new InvalidOperationException("paint top/bottom: non-positive outer wall spacing (caller must reject before segmentation)");
            }

            float t = r.GapFill ? 0.5f * w : w + (0.7f * sp);
            threshold = Scaled(t * 0.5f);
            spacing = sp;
        }

        if (multiples is not null && color > 0 && color < multiples.Length && multiples[color] > 1 && width > 0f)
        {
            int depth = (2 * multiples[color]) - 1;
            return new Stat(Scaled(width), Scaled(spacing), threshold, Math.Max(top, depth), Math.Max(bottom, depth), true);
        }

        return new Stat(Scaled(width), Scaled(spacing), threshold, top, bottom);
    }

    private static float Scaled(float mm) => (float)(mm / 1e-6);

    private static T?[][] NewGrid<T>(int states, int n)
        where T : class
    {
        var grid = new T?[states][];
        for (int s = 0; s < states; s++)
        {
            grid[s] = new T?[n];
        }

        return grid;
    }

    /// <summary>壳行按来源层升序追加（每个来源层对同一目标层至多一行，次序唯一）。</summary>
    private static void AppendByOrigin(List<PolygonSet> into, List<(int From, PolygonSet Row)>? rows)
    {
        if (rows is null)
        {
            return;
        }

        StableSort.Sort(rows, Comparer<(int From, PolygonSet Row)>.Create(static (a, b) => a.From.CompareTo(b.From)));
        foreach ((int _, PolygonSet row) in rows)
        {
            into.Add(row);
        }
    }

    private static List<PolygonSet>[][] NewLists(int states, int n)
    {
        var grid = new List<PolygonSet>[states][];
        for (int s = 0; s < states; s++)
        {
            grid[s] = new List<PolygonSet>[n];
            for (int i = 0; i < n; i++)
            {
                grid[s][i] = [];
            }
        }

        return grid;
    }
}
