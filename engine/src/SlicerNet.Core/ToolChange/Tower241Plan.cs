using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// 官方 2.4.1 普通塔的规划结果：塔宽、塔深、块、逐层块深与层型、逐层逐次换刀的段深与长度（首层特例之后）。全部量照原版按 float 求（<see cref="Tower241Float"/>）；
/// 塔局部坐标自墙中心线矩形左下角起，首块起于 w。线宽分定位（<see cref="PositionWidth"/>，w_max）与出料（<see cref="FilamentWidth"/>，按耗材所在头）两类。
/// </summary>
internal sealed class Tower241Plan
{
    /// <summary>塔宽 W（<c>m_wipe_tower_width</c>，肋形墙定宽之后）。</summary>
    public required float Width { get; init; }

    /// <summary>定位线宽 w_max（原版 <c>m_perimeter_width</c> 作偏移时）。</summary>
    public required float PositionWidth { get; init; }

    /// <summary>塔深 D = Σ 块深 + w（<c>m_wipe_tower_depth</c>；Σ = 0 时为 0）。</summary>
    public required float Depth { get; init; }

    /// <summary>逐耗材的塔线宽 w_f（按 <see cref="FilamentId"/> 下标；未用到的耗材为 0）。</summary>
    public required float[] FilamentWidth { get; init; }

    /// <summary>块的类别（块下标即原版 <c>m_wipe_tower_blocks</c> 的次序）。</summary>
    public required int[] Categories { get; init; }

    /// <summary>块深（各层最大）。</summary>
    public required float[] BlockDepth { get; init; }

    /// <summary>块起点（塔局部 Y；首块 = w）。</summary>
    public required float[] BlockStart { get; init; }

    /// <summary>逐块逐塔层的块深（自塔顶向下的后缀最大；开 framework 时各层取首层）。</summary>
    public required float[][] BlockLayerDepth { get; init; }

    /// <summary>逐块逐塔层的层型。</summary>
    public required TowerBlockLayerType[][] Types { get; init; }

    /// <summary>逐塔层的规划深（<c>m_plan[t].depth</c> = Σ 块的逐层深）。</summary>
    public required float[] LayerDepth { get; init; }

    /// <summary>逐塔层的层厚（float）。</summary>
    public required float[] LayerHeight { get; init; }

    /// <summary>逐塔层逐次换刀的规划量（首层已按特例改过）。</summary>
    public required Tower241Float.Change[][] Changes { get; init; }

    /// <summary>逐塔层逐次换刀的入参。</summary>
    public required Tower241Float.ChangeInputs[][] Inputs { get; init; }

    /// <summary>逐塔层的换刀（耗材对与量）。</summary>
    public required IReadOnlyList<IReadOnlyList<TowerEvent>> Events { get; init; }

    /// <summary>肋宽 <c>m_rib_width</c> = min(配置肋宽, min(D, W)/2)。</summary>
    public float RibWidth { get; init; }

    /// <summary>肋长 <c>m_rib_length</c> = max(对角线, max(对角线, 按塔高保底) + 额外肋长)；按塔高保底 = √2 × 按塔高的最小塔深，只在肋形墙且塔深不足时生效
    /// 〔上游 OrcaSlicer 2.5.2 WipeTower2.cpp 2510–2520，D-TCO-041 A〕。</summary>
    public float RibLength { get; init; }

    /// <summary>逐耗材的类别（同 <see cref="TowerSizingInputs.CategoryOf"/>）。</summary>
    public required int[] FilamentCategory { get; init; }

    /// <summary>类别 <paramref name="category"/> 的块下标；没有时 −1。</summary>
    public int BlockOf(int category) => Array.IndexOf(Categories, category);

    /// <summary>本层换刀段深之和（<c>toolchanges_depth()</c>）。</summary>
    public float ToolchangesDepth(int t)
    {
        float sum = 0f;
        foreach (Tower241Float.Change c in Changes[t])
        {
            sum += c.RequiredDepth;
        }

        return sum;
    }

    /// <summary>float 长度（mm）→ nm（四舍五入到最近，binary64 中求）。</summary>
    internal static long Nm(float mm) => checked((long)Mixed.CText.RoundHalfAway((double)mm * 1e6));

    /// <summary>块布局的 nm 表示（只给分块的下游：规划深、层型、块下标）。块起点以首块为 0。</summary>
    internal TowerBlockLayout ToLayout()
    {
        int m = Categories.Length;
        var depth = new long[m];
        var start = new long[m];
        var layer = new long[m][];
        for (int k = 0; k < m; k++)
        {
            depth[k] = Nm(BlockDepth[k]);
            start[k] = Nm(BlockStart[k] - PositionWidth);
            layer[k] = Array.ConvertAll(BlockLayerDepth[k], Nm);
        }

        return new TowerBlockLayout([.. Categories], depth, start, layer, Types, Array.ConvertAll(LayerDepth, Nm));
    }
}

/// <summary>
/// 官方 2.4.1 的塔规划〔2.4.1 GCode/WipeTower2.cpp：plan_tower_new、generate_wipe_tower_blocks、add_depth_to_block、
/// update_all_layer_depth、set_toolchange〕照译。
/// </summary>
internal static class Tower241Planner
{
    private const int SolidLookahead = 4;

    /// <summary>原版 <c>EPSILON</c>（libslic3r.h，double）。</summary>
    private const double RibEpsilon = 1e-4;

    internal static float F(long nm) => (float)(nm / 1e6);

    internal static Tower241Float.ChangeInputs Inputs(TowerSizingInputs s, TowerEvent e, float towerWidth, float positionWidth, float[] widths) =>
        new(towerWidth, positionWidth, widths[e.From.Value], widths[e.To.Value], (float)e.UnloadMm3, e.UnloadMm3 > 0, (float)s.RammingLineWidthRatio,
            (float)s.ExtraFlow, Tower241Float.ExtraSpacingOf(s.WipeTowerExtraSpacingPercent), (float)(s.WipeTowerExtraSpacingPercent / 100.0 * s.ExtraFlow),
            s.WideTowerLine ? F(TowerSizer.RammingWidth(s, e.From)) : 0f);   // 塔宽线：卸料线宽照原版

    /// <summary>
    /// 一次换刀的段深（<c>set_toolchange</c>）；<paramref name="exact"/>（<c>u1tco_purge_exact</c>）时冲刷深改为按满框宽行擦够即止所需的行数 × 行距。
    /// 不可规划时 null（E-TC-003）。
    /// </summary>
    internal static Tower241Float.Change? Segment(in Tower241Float.ChangeInputs c, float h, float wipeVolume, bool exact)
    {
        if (Tower241Float.SetToolchange(c, h, wipeVolume) is not Tower241Float.Change ch)
        {
            return null;
        }

        if (!exact)
        {
            return ch;
        }

        float rowLen = c.TowerWidth - c.PositionWidth - c.PositionWidth;
        if (!(rowLen > 0f))
        {
            return null;
        }

        // 冲刷循环：每行减去框宽，余量 < WT_EPSILON 即停〔2.4.1 WipeTower2.cpp〕。
        float left = ch.WipeLength;
        int rows = 0;
        do
        {
            rows++;
            left -= rowLen;
            if (rows > 1_000_000)
            {
                return null;
            }
        }
        while (left >= Tower241Float.WtEpsilon);

        float wipeDepth = rows * (c.ExtraSpacingWipe * c.ToWidth);
        return new Tower241Float.Change(ch.RammingDepth + wipeDepth, ch.RammingDepth, ch.WipeLength, ch.RammingLength, ch.WipeVolume);
    }

    /// <summary>
    /// 塔规划（<c>plan_tower_new</c>）。<paramref name="thicknessNm"/>[t] 与 <paramref name="eventsByLayer"/>[t] 为塔层 t（含跳过 / 并掉的稀疏层，同原版 <c>m_plan</c>）。
    /// <paramref name="heightNm"/> 为塔高 H（末塔层层顶，原版 <c>m_wipe_tower_height</c> = <c>m_plan.back().z</c>），只用于肋形墙按塔高保底的肋长。任一段不可规划时 null。
    /// </summary>
    internal static Tower241Plan? Plan(TowerSizingInputs s, IReadOnlyList<long> thicknessNm, IReadOnlyList<IReadOnlyList<TowerEvent>> eventsByLayer, TowerWidths[] widths, long wMax, long heightNm)
    {
        ArgumentNullException.ThrowIfNull(s);
        int n = eventsByLayer.Count;
        var fw = new float[widths.Length];
        for (int f = 0; f < fw.Length; f++)
        {
            fw[f] = widths[f].W > 0 ? F(widths[f].W) : 0f;
        }

        var cat = new int[FilamentId.MaxCount];
        for (int f = 0; f < cat.Length; f++)
        {
            cat[f] = s.CategoryOf(new FilamentId(f));
        }

        float wPos = F(wMax);
        var heights = new float[n];
        for (int t = 0; t < n; t++)
        {
            heights[t] = F(thicknessNm[t]);
        }

        float width = F(s.PrimeTowerWidthNm);
        Tower241Float.Change[][]? changes = Changes(s, heights, eventsByLayer, width, wPos, fw, out Tower241Float.ChangeInputs[][] inputs);
        if (changes is null)
        {
            return null;
        }

        if (s.Outline.WallType == TowerWallType.Rib)
        {
            // 肋形墙：先按初始宽分块（不求层型），按 Σ 块深 + w 定宽，再按新宽重算每次换刀〔2.4.1 plan_tower_new〕。
            (_, float[] d0, _, _) = Blocks(changes, eventsByLayer, cat, s.TowerFramework, n);
            float sum = 0f;
            foreach (float d in d0)
            {
                sum += d;
            }

            width = Tower241Float.RibSquareWidth(sum, wPos, width);
            changes = Changes(s, heights, eventsByLayer, width, wPos, fw, out inputs);
            if (changes is null)
            {
                return null;
            }
        }

        (List<int> cats, float[] depth, float[][] layerDepth, float[] planDepth) = Blocks(changes, eventsByLayer, cat, s.TowerFramework, n);
        TowerBlockLayerType[][] types = Types(eventsByLayer, cat, cats, changes, layerDepth, wPos, n);

        // 首层特例（只改首层各次换刀的段深分配与长度，不改块深、块的逐层深与塔深）。
        if (n > 0)
        {
            for (int i = 0; i < changes[0].Length; i++)
            {
                changes[0][i] = Tower241Float.FirstLayer(changes[0][i], inputs[0][i], heights[0]);
            }
        }

        (float[] start, float towerDepth) = Tower241Float.BlockStarts(depth, wPos);

        // 肋长与肋宽：m_rib_length 初值 0。
        // 肋形墙按塔高保底：塔深不足按塔高的最小塔深时，肋延长到 √2 × 最小塔深（塔身不加大）〔上游 OrcaSlicer 2.5.2 WipeTower2.cpp 2510–2514，
        // "Like WipeTower::plan_tower_new()"；Bambu 2.9.2.62 WipeTower.cpp 1716–1754、Lix WipeTower2.cpp 2914 同；官方 2.4.1 没有，D-TCO-041 A〕。
        float ribLength = 0f;
        if (s.Outline.WallType == TowerWallType.Rib)
        {
            float minDepth = TowerEstimate.LimitDepthByHeight(F(heightNm));
            if ((double)towerDepth + RibEpsilon < minDepth)
            {
                ribLength = MathF.Max(ribLength, minDepth * MathF.Sqrt(2f));
            }
        }

        float diagonal = MathF.Sqrt((towerDepth * towerDepth) + (width * width));
        ribLength = MathF.Max(ribLength, diagonal);
        ribLength += F(s.Outline.ExtraRibLengthNm);
        ribLength = MathF.Max(diagonal, ribLength);
        float ribWidth = MathF.Min(F(s.Outline.RibWidthNm), MathF.Min(towerDepth, width) / 2f);
        return new Tower241Plan
        {
            RibWidth = ribWidth,
            RibLength = ribLength,
            Width = width,
            PositionWidth = wPos,
            Depth = towerDepth,
            FilamentWidth = fw,
            Categories = [.. cats],
            BlockDepth = depth,
            BlockStart = start,
            BlockLayerDepth = layerDepth,
            Types = types,
            LayerDepth = planDepth,
            LayerHeight = heights,
            Changes = changes,
            Inputs = inputs,
            Events = eventsByLayer,
            FilamentCategory = cat,
        };
    }

    private static Tower241Float.Change[][]? Changes(
        TowerSizingInputs s, float[] heights, IReadOnlyList<IReadOnlyList<TowerEvent>> eventsByLayer, float width, float wPos, float[] fw, out Tower241Float.ChangeInputs[][] inputs)
    {
        int n = eventsByLayer.Count;
        var changes = new Tower241Float.Change[n][];
        inputs = new Tower241Float.ChangeInputs[n][];
        for (int t = 0; t < n; t++)
        {
            IReadOnlyList<TowerEvent> evs = eventsByLayer[t];
            changes[t] = new Tower241Float.Change[evs.Count];
            inputs[t] = new Tower241Float.ChangeInputs[evs.Count];
            for (int i = 0; i < evs.Count; i++)
            {
                Tower241Float.ChangeInputs c = Inputs(s, evs[i], width, wPos, fw);
                if (Segment(c, heights[t], (float)evs[i].WipeMm3, s.PurgeExact) is not Tower241Float.Change ch)
                {
                    return null;
                }

                inputs[t][i] = c;
                changes[t][i] = ch;
            }
        }

        return changes;
    }

    /// <summary>分块（<c>generate_wipe_tower_blocks</c> 第 1–4 步）：块类别（建块次序）、块深、逐层块深、逐层规划深。</summary>
    private static (List<int> Cats, float[] Depth, float[][] LayerDepth, float[] PlanDepth) Blocks(
        Tower241Float.Change[][] changes, IReadOnlyList<IReadOnlyList<TowerEvent>> eventsByLayer, int[] cat, bool framework, int n)
    {
        // 1. 逐层逐次换刀：卸料深记到换出类别、冲刷深记到换入类别（同层同类累加，按首次出现次序）。
        // 2.–3. 每层的类别 → 深表按 MSVC 哈希表次序迭代，逐层建块（块深取各层最大）。
        var cats = new List<int>();
        var raw = new List<float[]>();
        var depth = new List<float>();
        for (int t = 0; t < n; t++)
        {
            var entries = new List<(int Cat, float Depth)>();
            for (int i = 0; i < eventsByLayer[t].Count; i++)
            {
                TowerEvent e = eventsByLayer[t][i];
                Tower241Float.Change c = changes[t][i];
                Add(entries, cat[e.From.Value], c.RammingDepth);
                Add(entries, cat[e.To.Value], c.RequiredDepth - c.RammingDepth);
            }

            var map = new MsvcIntMap<float>();
            foreach ((int k, float d) in entries)
            {
                map.Set(k, d);
            }

            foreach (KeyValuePair<int, float> kv in map.Items())
            {
                int b = cats.IndexOf(kv.Key);
                if (b < 0)
                {
                    b = cats.Count;
                    cats.Add(kv.Key);
                    raw.Add(new float[n]);
                    depth.Add(0f);
                }

                depth[b] = MathF.Max(depth[b], kv.Value);
                raw[b][t] = kv.Value;
            }
        }

        int m = cats.Count;
        var layerDepth = new float[m][];
        for (int b = 0; b < m; b++)
        {
            layerDepth[b] = (float[])raw[b].Clone();
        }

        // 4. 自塔顶向下取后缀最大，逐层规划深为 Σ 块；framework 各层取首层。
        var plan = new float[n];
        for (int t = n - 1; t >= 0; t--)
        {
            plan[t] = 0f;
            for (int b = 0; b < m; b++)
            {
                if (t < n - 1)
                {
                    layerDepth[b][t] = MathF.Max(layerDepth[b][t], layerDepth[b][t + 1]);
                }

                plan[t] += layerDepth[b][t];
            }
        }

        if (framework)
        {
            for (int t = 1; t < n; t++)
            {
                plan[t] = 0f;
                for (int b = 0; b < m; b++)
                {
                    layerDepth[b][t] = layerDepth[b][0];
                    plan[t] += layerDepth[b][t];
                }
            }
        }

        // 原版块深是这一步之前记下的各层最大（与后缀最大的首层相同）。
        return (cats, [.. depth], layerDepth, plan);
    }

    private static void Add(List<(int Cat, float Depth)> list, int cat, float d)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Cat == cat)
            {
                list[i] = (cat, list[i].Depth + d);
                return;
            }
        }

        list.Add((cat, d));
    }

    private static TowerBlockLayerType[][] Types(
        IReadOnlyList<IReadOnlyList<TowerEvent>> eventsByLayer, int[] cat, List<int> cats, Tower241Float.Change[][] changes, float[][] layerDepth, float wPos, int n)
    {
        // 每层每类的原始用量（第 2 步的表；缺类取 0，同 operator[]）。
        var raw = new Dictionary<int, float>[n];
        for (int t = 0; t < n; t++)
        {
            raw[t] = [];
            for (int i = 0; i < eventsByLayer[t].Count; i++)
            {
                TowerEvent e = eventsByLayer[t][i];
                int a = cat[e.From.Value], c = cat[e.To.Value];
                raw[t][a] = raw[t].GetValueOrDefault(a) + changes[t][i].RammingDepth;
                raw[t][c] = raw[t].GetValueOrDefault(c) + (changes[t][i].RequiredDepth - changes[t][i].RammingDepth);
            }
        }

        // 本层用到的类别：本层全部换刀的换出、换入；无换刀层取当前耗材。
        FilamentId? firstTool = null;
        foreach (IReadOnlyList<TowerEvent> layer in eventsByLayer)
        {
            if (layer.Count > 0)
            {
                firstTool = layer[0].From;
                break;
            }
        }

        var used = new HashSet<int>[n];
        for (int t = 0; t < n; t++)
        {
            var set = new HashSet<int>();
            if (eventsByLayer[t].Count == 0)
            {
                set.Add(firstTool is FilamentId ft ? cat[ft.Value] : 0);   // 无换刀的塔：get_filament_category(-1) 越界取 0
            }
            else
            {
                foreach (TowerEvent e in eventsByLayer[t])
                {
                    set.Add(cat[e.From.Value]);
                    set.Add(cat[e.To.Value]);
                }

                firstTool = eventsByLayer[t][^1].To;
            }

            used[t] = set;
        }

        var types = new TowerBlockLayerType[cats.Count][];
        for (int b = 0; b < cats.Count; b++)
        {
            int k = cats[b];
            var ty = new TowerBlockLayerType[n];
            for (int t = 0; t < n; t++)
            {
                if (raw[t].GetValueOrDefault(k) < layerDepth[b][t] - wPos)
                {
                    bool cur = used[t].Contains(k);
                    for (int lc = SolidLookahead; lc > 0; lc--)
                    {
                        if (t + lc < n && used[t + lc].Contains(k) != cur)
                        {
                            ty[t] = TowerBlockLayerType.Solid;
                            break;
                        }
                    }
                }

                if (t > 0)
                {
                    if (used[t].Contains(k) != used[t - 1].Contains(k))
                    {
                        ty[t] = TowerBlockLayerType.Contact;
                    }

                    if (ty[t - 1] == TowerBlockLayerType.Contact && ty[t] != TowerBlockLayerType.Contact)
                    {
                        ty[t] = TowerBlockLayerType.ContactUp;
                    }
                }
            }

            types[b] = ty;
        }

        return types;
    }
}
