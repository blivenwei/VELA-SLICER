using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.ToolChange;

internal enum TowerBlockLayerType : byte
{
    Normal = 0,
    Contact = 1,
    Solid = 2,
    ContactUp = 3,
}

/// <summary>普通塔的粘附类别分块：块的类别、块深、块起点、逐塔层块深（后缀最大）、层型与本层规划深。块的下标即原版 <c>m_wipe_tower_blocks</c> 的次序。</summary>
internal sealed record TowerBlockLayout(
    int[] Categories, long[] DepthNm, long[] StartNm, long[][] LayerDepthNm, TowerBlockLayerType[][] Types, long[] PlanDepthNm)
{
    /// <summary>内区深 D = Σ_k d_k。</summary>
    public long TotalDepthNm
    {
        get
        {
            long d = 0;
            foreach (long x in DepthNm)
            {
                d = checked(d + x);
            }

            return d;
        }
    }

    /// <summary>类别 <paramref name="category"/> 的块下标；没有该块时 −1。</summary>
    public int BlockOf(int category) => Array.IndexOf(Categories, category);
}

/// <summary>分块规划，照〔2.4.1〕WipeTower2.cpp <c>generate_wipe_tower_blocks</c> 等翻译；段深取本库的带（<see cref="TowerSizer.Band"/> 的“分开写”一支）。</summary>
internal static class TowerCategoryBlocks
{
    private const int SolidLookahead = 4;

    internal static bool Active(TowerSizingInputs s, IReadOnlyList<IReadOnlyList<TowerEvent>> eventsByLayer)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(eventsByLayer);
        if (s.Categories is null)
        {
            return false;
        }

        int? seen = null;
        foreach (IReadOnlyList<TowerEvent> layer in eventsByLayer)
        {
            foreach (TowerEvent e in layer)
            {
                foreach (FilamentId f in (ReadOnlySpan<FilamentId>)[e.From, e.To])
                {
                    int c = s.CategoryOf(f);
                    if (seen is int c0 && c0 != c)
                    {
                        return true;
                    }

                    seen ??= c;
                }
            }
        }

        return false;
    }

    /// <summary>一次换刀拆成的两段深：卸料段（换出类别）与冲刷段（换入类别）。不可规划时 null（E-TC-003）。</summary>
    internal static (long Unload, long Wipe, bool UnloadRows)? Parts(
        TowerEvent e, long planWidth, long h, bool first, TowerWidths[] widths, long wMax, ExactRational fx, bool exact)
    {
        if (TowerSizer.Band(e, planWidth, h, first, widths, wMax, fx, classic: false, exact) is not BandPlan b)
        {
            return null;
        }

        return (b.UnloadDepth, checked(b.Depth - b.UnloadDepth), b.Nu > 0);
    }

    /// <summary>分块布局。<paramref name="thicknessNm"/>[t] 与 <paramref name="eventsByLayer"/>[t] 为塔层 t（含跳过 / 并掉的稀疏层，同原版
    /// <c>m_plan</c>）。任一段不可规划时 null。</summary>
    internal static TowerBlockLayout? Plan(
        TowerSizingInputs s, IReadOnlyList<long> thicknessNm, IReadOnlyList<IReadOnlyList<TowerEvent>> eventsByLayer, long planWidth,
        TowerWidths[] widths, long wMax, ExactRational fx)
    {
        ArgumentNullException.ThrowIfNull(s);
        int n = eventsByLayer.Count;

        var entries = new List<(int Cat, long Depth)>[n];
        for (int t = 0; t < n; t++)
        {
            var list = new List<(int Cat, long Depth)>();
            foreach (TowerEvent e in eventsByLayer[t])
            {
                if (Parts(e, planWidth, thicknessNm[t], t == 0, widths, wMax, fx, s.PurgeExact) is not var (du, dw, _))
                {
                    return null;
                }

                Add(list, s.CategoryOf(e.From), du);
                Add(list, s.CategoryOf(e.To), dw);
            }

            entries[t] = list;
        }

        // 2.–3. 每层的类别 → 深表按哈希表次序迭代，逐层建块（块深取各层最大）；次序照官方 Windows 构建（MSVC）。
        var cats = new List<int>();
        var raw = new List<long[]>();
        var depth = new List<long>();
        for (int t = 0; t < n; t++)
        {
            var map = new MsvcIntMap<long>();
            foreach ((int cat, long d) in entries[t])
            {
                map.Set(cat, d);
            }

            foreach (KeyValuePair<int, long> kv in map.Items())
            {
                int k = cats.IndexOf(kv.Key);
                if (k < 0)
                {
                    k = cats.Count;
                    cats.Add(kv.Key);
                    raw.Add(new long[n]);
                    depth.Add(0);
                }

                depth[k] = Math.Max(depth[k], kv.Value);
                raw[k][t] = kv.Value;
            }
        }

        int m = cats.Count;

        var layerDepth = new long[m][];
        for (int k = 0; k < m; k++)
        {
            layerDepth[k] = new long[n];
            long run = 0;
            for (int t = n - 1; t >= 0; t--)
            {
                run = Math.Max(run, raw[k][t]);
                layerDepth[k][t] = run;
            }

            if (s.TowerFramework)
            {
                for (int t = 1; t < n; t++)
                {
                    layerDepth[k][t] = layerDepth[k][0];
                }
            }
        }

        var start = new long[m];
        for (int k = 1; k < m; k++)
        {
            start[k] = checked(start[k - 1] + depth[k - 1]);
        }

        var plan = new long[n];
        for (int t = 0; t < n; t++)
        {
            for (int k = 0; k < m; k++)
            {
                plan[t] = checked(plan[t] + layerDepth[k][t]);
            }
        }

        return new TowerBlockLayout([.. cats], [.. depth], start, layerDepth, Types(s, eventsByLayer, cats, raw, layerDepth, wMax), plan);
    }

    private static void Add(List<(int Cat, long Depth)> list, int cat, long d)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Cat == cat)
            {
                list[i] = (cat, checked(list[i].Depth + d));
                return;
            }
        }

        list.Add((cat, d));
    }

    private static TowerBlockLayerType[][] Types(
        TowerSizingInputs s, IReadOnlyList<IReadOnlyList<TowerEvent>> eventsByLayer, List<int> cats, List<long[]> raw, long[][] layerDepth, long wMax)
    {
        int n = eventsByLayer.Count;

        // 本层用到的类别：本层全部换刀的换出、换入；无换刀层取当前耗材（首个有换刀层的首个换出，之后为上一个有换刀层的末个换入）。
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
                if (firstTool is FilamentId ft)
                {
                    set.Add(s.CategoryOf(ft));
                }
            }
            else
            {
                foreach (TowerEvent e in eventsByLayer[t])
                {
                    set.Add(s.CategoryOf(e.From));
                    set.Add(s.CategoryOf(e.To));
                }

                firstTool = eventsByLayer[t][^1].To;
            }

            used[t] = set;
        }

        var types = new TowerBlockLayerType[cats.Count][];
        for (int k = 0; k < cats.Count; k++)
        {
            int cat = cats[k];
            var ty = new TowerBlockLayerType[n];
            for (int t = 0; t < n; t++)
            {
                if (raw[k][t] < layerDepth[k][t] - wMax)
                {
                    bool cur = used[t].Contains(cat);
                    for (int lc = SolidLookahead; lc > 0; lc--)
                    {
                        if (t + lc < n && used[t + lc].Contains(cat) != cur)
                        {
                            ty[t] = TowerBlockLayerType.Solid;
                            break;
                        }
                    }
                }

                if (t > 0)
                {
                    if (used[t].Contains(cat) != used[t - 1].Contains(cat))
                    {
                        ty[t] = TowerBlockLayerType.Contact;
                    }

                    if (ty[t - 1] == TowerBlockLayerType.Contact && ty[t] != TowerBlockLayerType.Contact)
                    {
                        ty[t] = TowerBlockLayerType.ContactUp;
                    }
                }
            }

            types[k] = ty;
        }

        return types;
    }
}
