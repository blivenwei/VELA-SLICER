using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Arrange.Nest;

/// <summary>
/// 首次适配选择（libnest2d <c>_FirstFitSelection</c>）。
/// 件按排序函数排好后逐个尝试所有已开的盘，取"所有盘总分"最小的盘；都放不下时开新盘；空盘也放不下的判为放不下。
/// </summary>
internal sealed class FirstFitSelection
{
    internal const int BinIdUnfit = -1;

    internal const int MaxNumPlates = 36;

    internal const double LargeCostToReject = 1e7;

    /// <summary>每靠后一块盘加的分，使件尽量少占盘。</summary>
    private const double CostOfNewPlate = 0.1;

    private readonly List<NItem> _store = [];

    internal Action<int, NItem>? Progress;

    internal Func<bool> StopCondition = static () => false;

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

        Func<NItem, NItem, bool> sortfunc = pconfig.SortFunc ?? DefaultSort;

        // 原版 std::sort 不稳定；这里用稳定排序，只影响排序键完全相同的件的先后。
        Collections.StableSort.Sort(_store, Comparer<NItem>.Create((a, b) => sortfunc(a, b) ? -1 : sortfunc(b, a) ? 1 : 0));

        int itemId = 0;
        Func<bool> cancelled = StopCondition;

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
            double scoreAllPlatesBest = double.MaxValue;
            PackResult resultBest = new();
            int j = 0;
            while (!wasPacked && !cancelled() && placers.Count <= MaxNumPlates)
            {
                for (; j < placers.Count && j < MaxNumPlates && !cancelled(); j++)
                {
                    PackResult result = placers[j].Pack(cur, remaining);
                    double scoreAllPlates = result.Score + (CostOfNewPlate * j);
                    for (int i = 0; i < placers.Count; i++)
                    {
                        scoreAllPlates += placers[i].Score;
                    }

                    if (result.Score >= 0 && result.Score < LargeCostToReject && scoreAllPlates < scoreAllPlatesBest)
                    {
                        scoreAllPlatesBest = scoreAllPlates;
                        bestBedId = j;
                        resultBest = result;
                    }
                }

                if (bestBedId >= 0)
                {
                    wasPacked = true;
                    j = bestBedId;
                    cur.BinId = j;
                    cur.ItemIdValue = itemId++;
                    placers[j].Accept(resultBest);
                    Progress?.Invoke(itemId, placers[j].Items[^1]);
                    break;
                }

                if (cancelled())
                {
                    break;
                }

                // 最后一块盘上还没有件（只有塔、排除区）也放不下：先清掉校准件再试一次，仍放不下即判为放不下。
                if (placers.Count > 0 && placers[^1].IsEmpty)
                {
                    if (j == placers.Count && !cur.HasTriedWithoutCali)
                    {
                        cur.HasTriedWithoutCali = true;
                        placers[^1].ClearItems(static itm => itm.IsExtrusionCaliObject);
                        j--;
                        continue;
                    }

                    cur.BinId = BinIdUnfit;

                    // 去掉这块空盘：下一件先试已有的盘。
                    if (placers.Count > 1)
                    {
                        placers.RemoveAt(placers.Count - 1);
                    }

                    break;
                }

                if (placers.Count >= MaxNumPlates)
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

                j = placers.Count - 1;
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
}
