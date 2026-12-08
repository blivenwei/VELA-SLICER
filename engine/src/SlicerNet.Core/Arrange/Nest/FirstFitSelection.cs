using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Arrange.Nest;

/// <summary>
/// 首次适配选择（libnest2d <c>_FirstFitSelection</c> 与 <c>SelectionBoilerplate::remove_unpackable_items</c>）。
/// 件按排序函数排好后逐个尝试所有已开的盘，取"所有盘总分"最小的盘；都放不下时开新盘。
/// </summary>
internal sealed class FirstFitSelection
{
    internal const int BinIdUnfit = -1;

    internal const int MaxNumPlates = 36;

    internal const double LargeCostToReject = 1e7;

    private readonly List<NItem> _store = [];

    internal Action<int, NItem>? Progress;

    internal Func<bool> StopCondition = static () => false;

    /// <summary><paramref name="pconfig"/> 照原版按引用修改（ExcludedItems 追加排除区）。</summary>
    internal void PackItems(List<NItem> items, NestBin bin, PlacerConfig pconfig)
    {
        _store.Clear();
        var placers = new List<NfpPlacer>(items.Count);

        var fixedBins = new List<List<NItem>>();
        foreach (NItem itm in items)
        {
            if (itm.IsFixed)
            {
                if (itm.BinId < 0)
                {
                    itm.BinId = 0;
                }

                int binidx = itm.BinId;
                while (fixedBins.Count <= binidx)
                {
                    fixedBins.Add([]);
                }

                fixedBins[binidx].Add(itm);
            }
            else
            {
                _store.Add(itm);
            }
        }

        foreach (NItem itm in pconfig.ExcludedRegions)
        {
            pconfig.ExcludedItems.Add(itm);
        }

        Func<NItem, NItem, bool> sortfunc = pconfig.SortFunc ?? DefaultSort;

        // 原版 std::sort 不稳定；这里用稳定排序，只影响排序键完全相同的件的先后。
        Collections.StableSort.Sort(_store, Comparer<NItem>.Create((a, b) => sortfunc(a, b) ? -1 : sortfunc(b, a) ? 1 : 0));

        int itemId = 0;
        Func<bool> cancelled = StopCondition;

        RemoveUnpackableItems(bin, pconfig);

        for (int it = 0; it < _store.Count && !cancelled(); ++it)
        {
            NItem cur = _store[it];
            if (cur.BinId == BinIdUnfit)
            {
                continue;
            }

            List<NItem> remaining = _store.GetRange(it + 1, _store.Count - it - 1);
            bool wasPacked = false;
            int bestBedId = -1;
            int bedIdFirstfit = -1;
            double score;
            double scoreAllPlates;
            double scoreAllPlatesBest = double.MaxValue;
            PackResult resultBest = new();
            PackResult resultFirstfit = new();
            int j = 0;
            while (!wasPacked && !cancelled())
            {
                for (; j < placers.Count && !wasPacked && !cancelled(); j++)
                {
                    PackResult result = placers[j].Pack(cur, remaining);
                    score = result.Score;
                    scoreAllPlates = score;
                    for (int i = 0; i < placers.Count; i++)
                    {
                        scoreAllPlates += placers[i].Score;
                    }

                    if (score >= 0 && score < LargeCostToReject)
                    {
                        if (bedIdFirstfit == -1)
                        {
                            bedIdFirstfit = j;
                            resultFirstfit = result;
                        }

                        if (scoreAllPlates < scoreAllPlatesBest)
                        {
                            scoreAllPlatesBest = scoreAllPlates;
                            bestBedId = j;
                            resultBest = result;
                        }
                    }
                }

                if (bestBedId == MaxNumPlates)
                {
                    // 已试遍所有盘：首次适配的盘也是最后一个时判为放不下，否则退回首次适配的盘。
                    if (bedIdFirstfit == MaxNumPlates)
                    {
                        cur.BinId = BinIdUnfit;
                        break;
                    }

                    bestBedId = bedIdFirstfit;
                    resultBest = resultFirstfit;
                }

                if (bestBedId >= 0)
                {
                    wasPacked = true;
                    j = bestBedId;
                    cur.BinId = j;
                    cur.ItemIdValue = itemId++;
                    placers[j].Accept(resultBest);
                    Progress?.Invoke(itemId, placers[j].Items[^1]);
                }

                if (wasPacked && cur.HasTriedWithExcluded)
                {
                    placers[j].ClearItems(static itm => itm.IsFixed && !itm.IsWipeTower);
                    if (fixedBins.Count >= placers.Count)
                    {
                        placers[j].Preload(fixedBins[placers.Count - 1]);
                    }
                }

                bool placerNotPacked = !wasPacked && placers.Count > 0 && j == placers.Count && placers[j - 1].PackedSize == 0;
                if (placerNotPacked)
                {
                    if (!cur.HasTriedWithExcluded)
                    {
                        cur.HasTriedWithExcluded = true;
                        placers[j - 1].ClearItems(static itm => itm.IsFixed && !itm.IsWipeTower);
                        placers[j - 1].Preload(pconfig.ExcludedItems);
                        j--;
                        continue;
                    }

                    placers[j - 1].ClearItems(static itm => itm.IsFixed && !itm.IsWipeTower);

                    // 原版无条件取 fixed_bins[placers.size() - 1]，下标越界为未定义行为；这里越界即不预载。
                    if (fixedBins.Count >= placers.Count)
                    {
                        placers[j - 1].Preload(fixedBins[placers.Count - 1]);
                    }
                }

                if (!wasPacked)
                {
                    // 原版在件永远放不进新开的空盘时会无限开盘；这里超过 max(MAX_NUM_PLATES, 固定件盘数) + 1 个盘即判为放不下。
                    if (placers.Count > Math.Max(MaxNumPlates, fixedBins.Count) + 1)
                    {
                        cur.BinId = BinIdUnfit;
                        break;
                    }

                    var placer = new NfpPlacer(bin) { PlateId = placers.Count };
                    placers.Add(placer);
                    placer.Configure(pconfig);
                    if (fixedBins.Count >= placers.Count)
                    {
                        placer.Preload(fixedBins[placers.Count - 1]);
                    }

                    // 照原版：新盘不预载 ExcludedItems（原版此行被注释掉）；排除区由胶水层作虚拟固定件经 excludes 传入，
                    // 只有件在空盘放不下时才改用 ExcludedItems 重试（上面的 has_tried_with_excluded 分支）。
                    j = placers.Count - 1;
                }
            }
        }

        // 原版 placers 析构时各自 clearItems()，即最终对齐；各排布器只对齐自己的件，析构次序无关。
        for (int k = placers.Count - 1; k >= 0; k--)
        {
            placers[k].ClearItems();
        }
    }

    /// <summary>优先级高者先，再热床温度高者先，再矮者先，再面积大者先。</summary>
    private static bool DefaultSort(NItem i1, NItem i2)
    {
        int p1 = i1.Priority;
        int p2 = i2.Priority;
        if (p1 != p2)
        {
            return p1 > p2;
        }

        return i1.BedTemp != i2.BedTemp ? i1.BedTemp > i2.BedTemp :
            i1.Height != i2.Height ? i1.Height < i2.Height : i1.Area() > i2.Area();
    }

    /// <summary>每件的副本试放进只预载了排除区的空盘，放不下（或面积 ≤ 0）的件标为 BIN_ID_UNFIT。末尾照原版析构该放置器（含最终对齐）。</summary>
    private void RemoveUnpackableItems(NestBin bin, PlacerConfig pcfg)
    {
        var p = new NfpPlacer(bin);
        p.Configure(pcfg);
        p.Preload(pcfg.ExcludedItems);
        for (int it = 0; it < _store.Count && !StopCondition(); it++)
        {
            NItem itm = _store[it];
            NItem cpy = itm.Clone();
            PackResult result = p.Pack(cpy);
            if (itm.Area() <= 0 || !result.Ok)
            {
                itm.BinId = BinIdUnfit;
            }
        }

        p.ClearItems();
    }
}
