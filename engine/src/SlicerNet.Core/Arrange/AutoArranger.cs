using System;
using System.Collections.Generic;
using SlicerNet.Core.Arrange.Nest;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Arrange;

/// <summary>
/// 配置 NFP 放置器（起点、对齐）、目标函数与排序，再交给首次适配选择。规则见 D-ARR-002。
/// 原版的两棵 boost R 树在这里是线性表：目标函数只取"与候选包围盒相交（闭区间）的件"的最小对齐分与"所有大件盒之并"，与遍历顺序无关，结果相同。
/// </summary>
internal sealed class AutoArranger
{
    private const double BigItemThreshold = 0.02;

    private readonly NestBin _bin;
    private readonly double _binArea;
    private readonly double _norm;
    private readonly PlacerConfig _pconf = new();
    private readonly ArrangeParams _params;
    private readonly FirstFitSelection _selector = new();
    private readonly PlacerConfig _nesterConfig;

    // before_packing 写入、目标函数读取的状态（目标函数在并行阶段被多线程同时调用，只读）。
    private List<NItem> _items = [];
    private List<NShape> _mergedPile = [];
    private List<NItem> _remaining = [];
    private NBox _pilebb;
    private readonly List<(NBox Box, int Index)> _bigIndex = [];
    private readonly List<(NBox Box, int Index)> _smallIndex = [];
    private NBox _bigBounds;
    private int[] _packedExtruders = [];
    private int _itemCount;

    internal AutoArranger(NestBin bin, ArrangeParams parameters, Action<int, string>? progressind, Func<bool>? stopcond)
    {
        _bin = bin;
        _binArea = Math.Abs(bin.Area()); // 顺 / 逆时针使面积可能为负
        _norm = Math.Sqrt(2.0 * _binArea);
        FillConfig(_pconf, parameters);
        _params = parameters;

        // 最佳物体中心不是床中心时，用 USER_DEFINED 对齐到指定位置。
        if (Math.Abs(_params.AlignCenter.X - 0.5) > 0.001 || Math.Abs(_params.AlignCenter.Y - 0.5) > 0.001)
        {
            NBox binbb = _bin.BoundingBox();
            _pconf.BestObjectPos = NestGeo.Add(
                binbb.Min,
                new Point2(NestGeo.RoundAway(binbb.Width * _params.AlignCenter.X), NestGeo.RoundAway(binbb.Height * _params.AlignCenter.Y)));
            _pconf.Alignment = Alignment.UserDefined;
        }

        _pconf.BeforePacking = BeforePacking;
        _pconf.ObjectFunction = GetObjFn();
        _pconf.OnPreload = OnPreload;

        Action<ArrangePolygon>? onPacked = parameters.OnPacked;
        if (progressind is not null || onPacked is not null)
        {
            _selector.Progress = (numFinished, lastPacked) =>
            {
                progressind?.Invoke(numFinished, lastPacked.Name);
                onPacked?.Invoke(new ArrangePolygon { BedIdx = lastPacked.BinId, Priority = lastPacked.Priority });
            };
        }

        if (stopcond is not null)
        {
            _selector.StopCondition = stopcond;
        }

        bool seq = parameters.IsSeqPrint;
        double printableHeight = parameters.PrintableHeight > 0 ? parameters.PrintableHeight : 1;
        _pconf.SortFunc = (i1, i2) =>
        {
            int p1 = i1.Priority;
            int p2 = i2.Priority;
            if (p1 != p2)
            {
                return p1 > p2;
            }

            if (seq)
            {
                return i1.BedTemp != i2.BedTemp ? i1.BedTemp > i2.BedTemp :
                    i1.Height != i2.Height ? i1.Height < i2.Height :
                    Math.Abs(i1.Area() / i2.Area() - 1) > 0.2 ? i1.Area() > i2.Area() :
                    FrontExtruder(i1) < FrontExtruder(i2);
            }

            // 单耗材件先，其余耗材多的先。
            int n1 = i1.ExtruderSet.Length;
            int n2 = i2.ExtruderSet.Length;
            if (n1 != n2)
            {
                return n1 == 1 || n2 == 1 ? n1 == 1 : n1 > n2;
            }

            return i1.BedTemp != i2.BedTemp ? i1.BedTemp > i2.BedTemp :
                !SequenceEqual(i1.ExtruderSet, i2.ExtruderSet) ? FrontExtruder(i1) < FrontExtruder(i2) :
                Math.Abs((i1.Height - i2.Height) / printableHeight) > 0.05 ? i1.Height > i2.Height : i1.Area() > i2.Area();
        };

        // 执行器持有一份副本。
        _nesterConfig = _pconf.Clone();
    }

    /// <summary>最小的耗材号；没有时取 0。</summary>
    private static int FrontExtruder(NItem i) => i.ExtruderSet.Length > 0 ? i.ExtruderSet[0] : 0;

    private static bool SequenceEqual(int[] a, int[] b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        for (int k = 0; k < a.Length; k++)
        {
            if (a[k] != b[k])
            {
                return false;
            }
        }

        return true;
    }

    private static void FillConfig(PlacerConfig pcfg, ArrangeParams parameters)
    {
        // 逐件打印从左下角开始，否则从右上角开始。
        pcfg.StartingPoint = parameters.IsSeqPrint ? Alignment.BottomLeft : Alignment.TopRight;
        pcfg.Alignment = parameters.DoFinalAlign ? Alignment.Center : Alignment.DontAlign;
        pcfg.Accuracy = parameters.Accuracy;
        pcfg.Parallel = parameters.Parallel;
    }

    private void BeforePacking(List<NShape> mergedPile, List<NItem> items, List<NItem> remaining)
    {
        _items = [.. items];
        _mergedPile = [.. mergedPile];
        _remaining = remaining;

        _pilebb = default;
        if (mergedPile.Count > 0)
        {
            _pilebb = NestGeo.Envelope(mergedPile);
            _pilebb.Defined = true;
        }

        _bigIndex.Clear();
        _smallIndex.Clear();
        _bigBounds = default;
        var extruders = new SortedSet<int>();
        for (int idx = 0; idx < _items.Count; ++idx)
        {
            NItem itm = _items[idx];

            // 目标函数会在并行阶段读这些缓存，先在此单线程填好（只填缓存，不改值）。
            itm.WarmCaches();
            if (itm.IsVirtObject)
            {
                continue;
            }

            NBox bb = itm.BoundingBox();
            if (IsBig(itm.Area()))
            {
                _bigBounds = _bigIndex.Count == 0 ? bb : Union(_bigBounds, bb);
                _bigIndex.Add((bb, idx));
            }

            _smallIndex.Add((bb, idx));
            foreach (int e in itm.ExtrudeIds)
            {
                extruders.Add(e);
            }
        }

        _packedExtruders = [.. extruders];
    }

    private static NBox Union(in NBox a, in NBox b) =>
        new(Math.Min(a.MinX, b.MinX), Math.Min(a.MinY, b.MinY), Math.Max(a.MaxX, b.MaxX), Math.Max(a.MaxY, b.MaxY), false);

    private bool IsBig(double a) => a / _binArea > BigItemThreshold;

    private double Norm(double val) => val / _norm;

    private double DistForBottomLeft(in NBox ibb, Point2 originPack)
    {
        double distCornerY = ibb.MinY - originPack.Y;
        double distCornerX = ibb.MinX - originPack.X;

        // 有旋转时尽量少占行
        double bindist = ibb.MaxY - ibb.MinY;
        if (distCornerX >= 0 && distCornerY >= 0)
        {
            bindist += distCornerY + 1 * distCornerX;
        }
        else
        {
            if (distCornerX < 0)
            {
                bindist += 10 * (-distCornerX);
            }

            if (distCornerY < 0)
            {
                bindist += 10 * (-distCornerY);
            }
        }

        return Norm(bindist);
    }

    private double DistToBin(in NBox ibb, Point2 originPack, Alignment startingPoint)
    {
        if (startingPoint == Alignment.BottomLeft)
        {
            return Norm(NestGeo.Distance(ibb.Min, originPack));
        }

        if (startingPoint == Alignment.TopRight)
        {
            return Norm(NestGeo.Distance(ibb.Max, originPack));
        }

        return Norm(NestGeo.Distance(ibb.Center, originPack));
    }

    /// <summary>返回得分与"已放堆 + 候选件"的包围盒。</summary>
    private (double Score, NBox FullBb) ObjFunc(NItem item, Point2 originPack)
    {
        NBox ibb = item.BoundingBox();
        NBox fullbb = NBox.Merge(_pilebb, ibb);
        NBox bigbb = _bigIndex.Count == 0 ? fullbb : _bigBounds;

        double score = 0;
        double itemArea = item.Area();
        bool bigitems = IsBig(itemArea) || _bigIndex.Count == 0;
        Alignment startingPoint = _pconf.StartingPoint;

        if (!_params.IsSeqPrint && bigitems && _remaining.Count > 0)
        {
            // BIG_ITEM
            if (startingPoint == Alignment.BottomLeft)
            {
                // 件的四角与中心到整堆中心的最近距离。
                Point2 cc = fullbb.Center;
                double nearest = Math.Min(NestGeo.Distance(ibb.Min, cc), NestGeo.Distance(ibb.Max, cc));
                nearest = Math.Min(nearest, NestGeo.Distance(ibb.Center, cc));
                nearest = Math.Min(nearest, NestGeo.Distance(new Point2(ibb.MinX, ibb.MaxY), cc));
                nearest = Math.Min(nearest, NestGeo.Distance(new Point2(ibb.MaxX, ibb.MinY), cc));
                score = (0.2 * Norm(nearest)) + (0.8 * DistForBottomLeft(ibb, originPack));
            }
            else
            {
                double dist = DistToBin(ibb, originPack, startingPoint);

                // 与邻件的对齐分：取与任一相交邻件（面积几乎相同）的最佳值。
                double alignmentScore = 1.0;
                List<(NBox Box, int Index)> index = IsBig(itemArea) ? _bigIndex : _smallIndex;
                bool anyResult = false;
                foreach ((NBox ebox, int idx) in index)
                {
                    if (!Intersects(ebox, ibb))
                    {
                        continue;
                    }

                    anyResult = true;
                    NItem p = _items[idx];
                    double parea = p.Area();
                    if (Math.Abs(1.0 - parea / itemArea) < 1e-6)
                    {
                        NBox bb = NBox.Merge(p.BoundingBox(), ibb);
                        long bbarea = bb.Area;
                        double ascore = 1.0 - (itemArea + parea) / bbarea;
                        if (ascore < alignmentScore)
                        {
                            alignmentScore = ascore;
                        }
                    }
                }

                double density = Math.Sqrt(Norm(fullbb.Width) * Norm(fullbb.Height));
                double r = (double)_remaining.Count / _itemCount;

                // 矩形件的对齐分更重要
                double alignmentWeight = Math.Max(0.3, 0.6 * itemArea / ibb.Area);

                // 剩件越少，密度越重要
                score = !anyResult
                    ? 0.50 * dist + 0.50 * density
                    : (1 - 0.2 - alignmentWeight) * dist + (1.0 - r) * 0.20 * density + alignmentWeight * alignmentScore;
            }
        }
        else if (bigitems && _remaining.Count == 0)
        {
            // LAST_BIG_ITEM
            if (startingPoint == Alignment.BottomLeft)
            {
                score = DistForBottomLeft(ibb, originPack);
            }
            else
            {
                score = _pilebb.Defined
                    ? 0.5 * Norm(NestGeo.Distance(ibb.Center, _pilebb.Center))
                    : 0.5 * Norm(NestGeo.Distance(ibb.Center, originPack));
            }
        }
        else
        {
            // SMALL_ITEM：主要围着已有的件摆
            score = startingPoint == Alignment.BottomLeft
                ? DistForBottomLeft(ibb, originPack)
                : 0.8 * Norm(NestGeo.Distance(ibb.Center, bigbb.Center)) + 0.2 * Norm(NestGeo.Distance(ibb.Center, originPack));
        }

        if (_params.IsSeqPrint)
        {
            double clearanceHeightToLid = _params.ClearanceHeightToLid;
            double clearanceHeightToRod = _params.ClearanceHeightToRod;
            bool hasRowHeightConflict = false;
            bool hasLidHeightConflict = false;
            long iy1 = ibb.MinY;
            long iy2 = ibb.MaxY;
            long ix1 = ibb.MinX;

            foreach (NItem p in _items)
            {
                if (p.IsVirtObject)
                {
                    continue;
                }

                NBox pbb = p.BoundingBox();
                long px1 = pbb.MinX;
                long py1 = pbb.MinY;
                long py2 = pbb.MaxY;
                long interMin = Math.Max(iy1, py1);
                long interMax = Math.Min(iy2, py2);

                // 比已有件低（先打印）时不得高过横杆；同行相交时左边的先打印。
                if (iy2 < py1)
                {
                    hasRowHeightConflict |= item.Height > clearanceHeightToRod;
                }
                else if (interMax - interMin > 0)
                {
                    double h = ix1 < px1 ? item.Height : p.Height;
                    hasRowHeightConflict |= h > clearanceHeightToRod;
                }

                // 只有最后一件可以高过盖子间隙
                hasLidHeightConflict |= p.Height > clearanceHeightToLid;
            }

            double lambda3 = FirstFitSelection.LargeCostToReject * 1.1;
            double lambda4 = FirstFitSelection.LargeCostToReject * 1.2;
            foreach (NItem p in _items)
            {
                if (p.IsVirtObject)
                {
                    continue;
                }

                if (!Arrangement.IsFilamentsCompatible(item.FilamentTempType, p.FilamentTempType))
                {
                    score += lambda3;
                }
            }

            score += lambda4 * (hasRowHeightConflict ? 1 : 0) + lambda4 * (hasLidHeightConflict ? 1 : 0);
        }
        else
        {
            // 高度接近的件尽量挨着：只看与候选件相交的邻件。
            const double HeightWeight = 0.1;
            double heightScore = 0;
            int neighbours = 0;
            foreach ((NBox ebox, int idx) in IsBig(itemArea) ? _bigIndex : _smallIndex)
            {
                if (Intersects(ebox, ibb))
                {
                    neighbours++;
                    heightScore += Math.Abs(item.Height - _items[idx].Height) / _params.PrintableHeight * Norm(NestGeo.Distance(ibb.Center, ebox.Center));
                }
            }

            if (neighbours > 0)
            {
                score = ((1 - HeightWeight) * score) + (HeightWeight * heightScore / neighbours);
            }

            foreach (NItem p in _items)
            {
                if (!p.IsVirtObject && !Arrangement.IsFilamentsCompatible(item.FilamentTempType, p.FilamentTempType))
                {
                    score += FirstFitSelection.LargeCostToReject;
                    break;
                }
            }
        }

        int[] packed = _packedExtruders;
        int[] mine = item.ExtruderSet;

        // 不允许同盘多色时：本件的颜色须都已在盘上（第一件可多色）。
        if (!_params.AllowMultiMaterialsOnSamePlate)
        {
            bool firstObject = packed.Length == 0;
            if (!(firstObject || Includes(packed, mine)))
            {
                score += FirstFitSelection.LargeCostToReject * 1.3;
            }
        }

        // 分层打印时尽量少换料（权重很小）
        if (!_params.IsSeqPrint)
        {
            score += 1 * (UnionCount(packed, mine) - packed.Length);
        }

        return (score, fullbb);
    }

    /// <summary>boost intersects（盒，闭区间）。</summary>
    private static bool Intersects(in NBox a, in NBox b) =>
        a.MinX <= b.MaxX && b.MinX <= a.MaxX && a.MinY <= b.MaxY && b.MinY <= a.MaxY;

    /// <summary>std::includes：升序 b 是升序 a 的子集。</summary>
    private static bool Includes(int[] a, int[] b)
    {
        int i = 0;
        foreach (int v in b)
        {
            while (i < a.Length && a[i] < v)
            {
                i++;
            }

            if (i == a.Length || a[i] != v)
            {
                return false;
            }

            i++;
        }

        return true;
    }

    private static int UnionCount(int[] a, int[] b)
    {
        int i = 0;
        int j = 0;
        int n = 0;
        while (i < a.Length || j < b.Length)
        {
            if (j == b.Length || (i < a.Length && a[i] < b[j]))
            {
                i++;
            }
            else if (i == a.Length || b[j] < a[i])
            {
                j++;
            }
            else
            {
                i++;
                j++;
            }

            n++;
        }

        return n;
    }

    /// <summary>有预载件时，目标函数只留基本得分，起点仍是盘的对应角（或中心）。</summary>
    private void OnPreload(List<NItem> items, PlacerConfig cfg)
    {
        if (items.Count == 0)
        {
            return;
        }

        NBox binbb = _bin.BoundingBox();
        Point2 startingPoint = cfg.StartingPoint switch
        {
            Alignment.BottomLeft => binbb.Min,
            Alignment.TopRight => binbb.Max,
            _ => binbb.Center,
        };
        cfg.ObjectFunction = item => ObjFunc(item, startingPoint).Score;
    }

    private Func<NItem, double> GetObjFn()
    {
        switch (_bin.Kind)
        {
            case BinKind.Box:
                {
                    NBox b = _bin.Box;
                    Point2 originPack = _pconf.StartingPoint == Alignment.Center ? b.Center :
                        _pconf.StartingPoint == Alignment.TopRight ? b.Max : b.Min;
                    return itm =>
                    {
                        (double score, NBox fullbb) = ObjFunc(itm, originPack);
                        double miss = _bin.Overfit(fullbb);
                        miss = miss > 0 ? miss : 0;
                        score += miss * miss;
                        if (score > FirstFitSelection.LargeCostToReject)
                        {
                            score = 1.5 * FirstFitSelection.LargeCostToReject;
                        }

                        return score;
                    };
                }

            case BinKind.Circle:
                {
                    NBox bb = _bin.BoundingBox();
                    Point2 originPack = _pconf.StartingPoint == Alignment.Center ? bb.Center : bb.Min;
                    return item =>
                    {
                        double score = ObjFunc(item, originPack).Score;
                        if (IsBig(item.Area()))
                        {
                            var mp = new List<NShape>(_mergedPile.Count + 1);
                            mp.AddRange(_mergedPile);
                            mp.Add(item.TransformedShape());
                            NShape chull = NestGeo.ConvexHull(mp);
                            double miss = _bin.Overfit(chull);
                            if (miss < 0)
                            {
                                miss = 0;
                            }

                            score += miss * miss;
                        }

                        return score;
                    };
                }

            default:
                {
                    NBox bb = _bin.BoundingBox();
                    Point2 originPack = _pconf.StartingPoint == Alignment.Center ? bb.Center : bb.Min;
                    return itm =>
                    {
                        double score = ObjFunc(itm, originPack).Score;
                        var mp = new List<NShape>(_mergedPile.Count + 1);
                        mp.AddRange(_mergedPile);
                        mp.Add(itm.TransformedShape());
                        NShape chull = NestGeo.ConvexHull(mp);
                        if (_pconf.StartingPoint == Alignment.BottomLeft)
                        {
                            if (!_bin.Contains(chull))
                            {
                                score += FirstFitSelection.LargeCostToReject;
                            }
                        }
                        else
                        {
                            double miss = _bin.Overfit(chull);
                            miss = miss > 0 ? miss : 0;
                            score += miss * miss;
                        }

                        return score;
                    };
                }
        }
    }

    internal void Execute(List<NItem> inp)
    {
        _bigIndex.Clear();
        _itemCount += inp.Count;
        _selector.PackItems(inp, _bin, _nesterConfig);
        _itemCount = 0;
    }

    /// <summary>照原版：BinId &lt; 0 的件 markAsFixedInBin 后不是固定件（选择阶段因 BIN_ID_UNFIT 跳过）。</summary>
    internal void Preload(List<NItem> fixeditems)
    {
        foreach (NItem itm in fixeditems)
        {
            itm.MarkAsFixedInBin(itm.BinId);
        }

        _itemCount += fixeditems.Count;
    }
}
