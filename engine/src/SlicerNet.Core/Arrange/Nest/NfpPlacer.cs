using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Arrange.Nest;

/// <summary>对齐 / 起点方式（<c>NfpPConfig::Alignment</c>）。</summary>
internal enum Alignment
{
    Center,
    BottomLeft,
    BottomRight,
    TopLeft,
    TopRight,
    DontAlign,
    UserDefined,
}

/// <summary>NFP 放置器的配置（<c>NfpPConfig</c>）。原版放置器按值复制配置（<see cref="Clone"/>）；件表在各副本间共享。</summary>
internal sealed class PlacerConfig
{
    internal double[] Rotations = [0.0, NestGeo.Pi / 2.0, NestGeo.Pi, 3 * NestGeo.Pi / 2];
    internal Alignment Alignment = Alignment.Center;
    internal Alignment StartingPoint = Alignment.Center;
    internal Point2 BestObjectPos;

    /// <summary>目标函数（原版第二个参数为已放件组，所有实现都不用，这里省去）。并行阶段会被多线程同时调用，须只读共享状态。</summary>
    internal Func<NItem, double>? ObjectFunction;
    internal float Accuracy = 0.65f;
    internal bool Parallel = true;
    internal Action<List<NShape>, List<NItem>, List<NItem>>? BeforePacking;
    internal Action<List<NItem>, PlacerConfig>? OnPreload;
    internal Func<NItem, NItem, bool>? SortFunc;
    internal List<NItem> ExcludedRegions = [];
    internal List<NItem> ExcludedItems = [];
    internal List<NItem> NonpreferedRegions = [];

    internal PlacerConfig Clone() => (PlacerConfig)MemberwiseClone();
}

internal sealed class PackResult
{
    internal readonly NItem? Item;
    internal readonly Point2 Move;
    internal readonly double Rot;
    internal readonly double Overfit;
    internal double Score = -1.11;

    internal PackResult(NItem item)
    {
        Item = item;
        Move = item.Translation;
        Rot = item.Rotation;
        Overfit = 1.0;
    }

    internal PackResult(double overfit = 1.0)
    {
        Item = null;
        Overfit = overfit;
    }

    internal bool Ok => Item is not null;
}

/// <summary>多边形周长上的相对位置 → 坐标（<c>EdgeCache</c>）。照原版只取相邻顶点间的边（不含闭合边）；每条边的方向角与其 cos / sin 预先算好。</summary>
internal sealed class EdgeCache
{
    private sealed class ContourCache
    {
        internal double[]? Corners;
        internal Point2[] EdgeFirst = [];
        internal double[] Cos = [];
        internal double[] Sin = [];
        internal double[] Distances = [];
        internal double FullDistance;
    }

    private readonly ContourCache _contour;
    private readonly ContourCache[] _holes;
    private double _accuracy = 1.0;

    internal EdgeCache(NShape sh)
    {
        _contour = Create(sh.Contour);
        _holes = new ContourCache[sh.Holes.Length];
        for (int h = 0; h < _holes.Length; h++)
        {
            _holes[h] = Create(sh.Holes[h]);
        }
    }

    private static ContourCache Create(Point2[] ring)
    {
        int m = Math.Max(0, ring.Length - 1);
        var c = new ContourCache
        {
            EdgeFirst = new Point2[m],
            Cos = new double[m],
            Sin = new double[m],
            Distances = new double[m],
        };
        for (int i = 0; i < m; i++)
        {
            Point2 a = ring[i];
            Point2 b = ring[i + 1];
            double dx = (double)b.X - a.X;
            double dy = (double)b.Y - a.Y;
            c.FullDistance += Math.Sqrt((dx * dx) + (dy * dy));
            c.Distances[i] = c.FullDistance;
            c.EdgeFirst[i] = a;

            // _Segment::angleToXaxis：atan2(dy, dx)，负号位时加 2π。
            double ang = Math.Atan2(b.Y - a.Y, b.X - a.X);
            if (double.IsNegative(ang))
            {
                ang += NestGeo.TwoPi;
            }

            c.Cos[i] = Math.Cos(ang);
            c.Sin[i] = Math.Sin(ang);
        }

        return c;
    }

    internal double Accuracy
    {
        set => _accuracy = value;
    }

    internal int HoleCount => _holes.Length;

    private long Stride(int n) => NestGeo.RoundAway(n / Math.Pow(n, Math.Pow(_accuracy, 1.0 / 3.0)));

    internal double[] Corners()
    {
        ContourCache c = _contour;
        if (c.Corners is not null)
        {
            return c.Corners;
        }

        int n = c.Distances.Length;
        var corners = new List<double> { 0.0, 0.0 };
        if (n > 0)
        {
            long s = Math.Max(1, Stride(n));
            for (long i = 0; i < n - 1; i += s)
            {
                corners.Add(c.Distances[i] / c.FullDistance);
            }
        }

        c.Corners = [.. corners];
        return c.Corners;
    }

    internal double[] Corners(int hidx)
    {
        ContourCache c = _holes[hidx];
        if (c.Corners is not null)
        {
            return c.Corners;
        }

        int n = c.Distances.Length;
        var corners = new List<double> { 0.0 };
        if (n > 0)
        {
            long s = Math.Max(1, Stride(n));
            for (long i = 0; i < n - 1; i += s)
            {
                corners.Add(c.Distances[i] / c.FullDistance);
            }
        }

        c.Corners = [.. corners];
        return c.Corners;
    }

    internal Point2 Coords(double distance) => Coords(_contour, distance);

    internal Point2 Coords(int hidx, double distance) => Coords(_holes[hidx], distance);

    private static Point2 Coords(ContourCache cache, double distance)
    {
        double[] distances = cache.Distances;
        if (distances.Length == 0)
        {
            return default;
        }

        if (distance > 1.0)
        {
            distance %= 1.0;
        }

        double d = distance * cache.FullDistance;

        // lower_bound
        int lo = 0;
        int hi = distances.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (distances[mid] < d)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        int idx = Math.Min(lo, distances.Length - 1); // 原版越界为未定义行为；只在浮点舍入使 d 超过末值时出现
        double ed = d - (idx > 0 ? distances[idx - 1] : 0);
        Point2 ret = cache.EdgeFirst[idx];
        return new Point2(ret.X + NestGeo.RoundAway(ed * cache.Cos[idx]), ret.Y + NestGeo.RoundAway(ed * cache.Sin[idx]));
    }
}

/// <summary>
/// NFP 放置器（libnest2d <c>_NofitPolyPlacer</c>，NfpLevel = CONVEX_ONLY）。
/// 原版析构函数调用 <see cref="ClearItems()"/>（含最终对齐 finalAlign），本移植由调用方在原版析构的位置显式调用。
/// </summary>
internal sealed class NfpPlacer
{
    private readonly double _norm;
    private double _score;
    private List<NShape> _mergedPile = [];

    internal readonly NestBin Bin;
    internal List<NItem> Items = new(50);
    internal PlacerConfig Config = new();
    internal int PlateId;

    internal NfpPlacer(NestBin bin)
    {
        Bin = bin;
        _norm = Math.Sqrt(Math.Abs(bin.Area()));
    }

    internal double Score => _score;

    internal void Configure(PlacerConfig config) => Config = config.Clone();

    internal int PackedSize
    {
        get
        {
            int size = 0;
            foreach (NItem itm in Items)
            {
                if (!itm.IsFixed)
                {
                    size++;
                }
            }

            return size;
        }
    }

    internal PackResult Pack(NItem item, List<NItem>? remaining = null) => TryPack(item, remaining);

    internal void Accept(PackResult r)
    {
        if (r.Ok)
        {
            NItem it = r.Item!;
            it.SetTranslation(r.Move);
            it.SetRotation(r.Rot);
            Items.Add(it);
            _mergedPile = Nfp.Merge(_mergedPile, it.TransformedShape());
            _score += r.Score;
        }
    }

    internal void ClearItems()
    {
        FinalAlign();
        Items.Clear();
    }

    /// <summary>先最终对齐，再删去满足条件的件。</summary>
    internal void ClearItems(Func<NItem, bool> clearFunc)
    {
        FinalAlign();
        var kept = new List<NItem>(Items.Count);
        foreach (NItem i in Items)
        {
            if (!clearFunc(i))
            {
                kept.Add(i);
            }
        }

        Items = kept;
    }

    internal void Preload(List<NItem> packedItems)
    {
        Items.AddRange(packedItems);
        Config.OnPreload?.Invoke(packedItems, Config);
    }

    /// <summary>件 trsh 相对已放各件的 NFP（逐件并行，按下标收集）与床的内拟合矩形之差。</summary>
    private List<NShape> CalcNfp(NItem trsh, in NBox bed)
    {
        trsh.TransformedShape();
        trsh.ReferenceVertex();
        trsh.RightmostTopVertex();
        trsh.LeftmostBottomVertex();
        foreach (NItem itm in Items)
        {
            itm.TransformedShape();
            itm.ReferenceVertex();
            itm.RightmostTopVertex();
            itm.LeftmostBottomVertex();
        }

        var nfps = new NShape[Items.Count];
        NShape orbp = trsh.TransformedShape();
        void One(int n)
        {
            NItem sh = Items[n];
            (NShape nfp, Point2 top) = Nfp.ConvexOnly(sh.TransformedShape(), orbp);
            nfps[n] = Nfp.CorrectPosition(nfp, top, sh.RightmostTopVertex(), trsh);
        }

        if (Config.Parallel && nfps.Length >= 8)
        {
            Parallel.For(0, nfps.Length, One);
        }
        else
        {
            for (int n = 0; n < nfps.Length; n++)
            {
                One(n);
            }
        }

        NShape inner = Nfp.InnerRectBed(bed, orbp);
        return NestGeo.DiffEx([inner], nfps);
    }

    /// <summary>形状 sliding 相对一组固定形状的 NFP（finalAlign 用）。</summary>
    private static List<NShape> CalcNfp(NShape sliding, List<NShape> stationarys, in NBox bed)
    {
        var nfps = new NShape[stationarys.Count];
        var slidingItem = new NItem(sliding);
        slidingItem.TransformedShape();
        for (int n = 0; n < nfps.Length; n++)
        {
            NShape stationary = stationarys[n];
            (NShape nfp, Point2 top) = Nfp.ConvexOnly(stationary, sliding);
            nfps[n] = Nfp.CorrectPosition(nfp, top, Nfp.RightmostUpVertex(stationary), slidingItem);
        }

        NShape inner = Nfp.InnerRectBed(bed, sliding);
        return NestGeo.DiffEx([inner], nfps);
    }

    private struct OptResult
    {
        internal double X;
        internal double Score;
    }

    private Func<NItem, double> DefaultObjective(NBox binbb)
    {
        double norm = _norm;
        Point2 origin = Config.Alignment == Alignment.BottomLeft ? binbb.Min : binbb.Center;
        NBox pbb = NestGeo.Envelope(_mergedPile);
        Alignment alignment = Config.Alignment;
        NestBin bin = Bin;
        return item =>
        {
            NBox ibb = item.BoundingBox();
            NBox fullbb = NBox.Merge(pbb, ibb);
            double score = NestGeo.Distance(ibb.Center, origin);
            if (alignment == Alignment.BottomLeft)
            {
                score = Math.Abs(ibb.Center.Y - origin.Y);
            }

            score /= norm;
            if (alignment == Alignment.DontAlign)
            {
                bool inside = fullbb.MinX >= binbb.MinX && fullbb.MaxX <= binbb.MaxX && fullbb.MinY >= binbb.MinY && fullbb.MaxY <= binbb.MaxY;
                score += inside ? 0 : norm;
            }
            else
            {
                double miss = bin.Overfit(fullbb);
                miss = miss > 0 ? miss : 0;
                score += Math.Pow(miss, 2);
            }

            return score;
        };
    }

    private PackResult TryPack(NItem item, List<NItem>? remaining)
    {
        bool canPack = false;
        double bestOverfit = double.MaxValue;
        List<NItem> remlist = remaining ?? [];
        double globalScore = double.MaxValue;

        Point2 initialTr = item.Translation;
        double initialRot = item.Rotation;
        Point2 finalTr = default;
        double finalRot = initialRot;
        List<NShape> nfps;

        NBox binbb = Bin.BoundingBox();
        Func<NItem, double> objfunc = Config.ObjectFunction ?? DefaultObjective(binbb);

        bool firstObject = true;
        foreach (NItem r in Items)
        {
            if (!(r.IsVirtObject && !r.IsWipeTower))
            {
                firstObject = false;
                break;
            }
        }

        double OverlapWithVirtObject()
        {
            if (Items.Count == 0)
            {
                return 0;
            }

            nfps = CalcNfp(item, binbb);
            Point2 v = item.ReferenceVertex();
            foreach (NShape nfp in nfps)
            {
                if (NestGeo.WithinPoint(v, nfp) || NestGeo.TouchesPoint(v, nfp))
                {
                    return 0;
                }
            }

            return 1;
        }

        if (firstObject)
        {
            SetInitialPosition(item);
            Point2 bestTr = item.Translation;
            double bestRot = item.Rotation;
            bestOverfit = Bin.Overfit(item.TransformedShape()) + OverlapWithVirtObject();

            foreach (double rot in Config.Rotations)
            {
                item.SetTranslation(initialTr);
                item.SetRotation(initialRot + rot);
                SetInitialPosition(item);
                double of = Bin.Overfit(item.TransformedShape());
                if (of + OverlapWithVirtObject() < bestOverfit)
                {
                    bestOverfit = of;
                    bestTr = item.Translation;
                    bestRot = item.Rotation;
                }
            }

            // 照原版只看 overfit（圆床只比半径、不看位置）；不另加 Contains 判断。
            canPack = bestOverfit <= 0;
            if (canPack)
            {
                globalScore = 0.2;
            }

            item.SetRotation(bestRot);
            item.SetTranslation(bestTr);
        }

        if (!canPack)
        {
            var mergedPile = new List<NShape>(_mergedPile);
            int maxIter = (int)MathF.Floor(1000 * Config.Accuracy);

            foreach (double rot in Config.Rotations)
            {
                item.SetTranslation(initialTr);
                item.SetRotation(initialRot + rot);
                item.BoundingBox();

                PlaceOutsideOfBin(item);
                nfps = CalcNfp(item, binbb);

                Point2 iv = item.ReferenceVertex();
                Point2 startpos = item.Translation;

                var ecache = new EdgeCache[nfps.Count];
                for (int k = 0; k < ecache.Length; k++)
                {
                    ecache[k] = new EdgeCache(nfps[k]) { Accuracy = Config.Accuracy };
                }

                Point2 GetNfpPoint(double relpos, int nfpidx, int hidx) =>
                    hidx < 0 ? ecache[nfpidx].Coords(relpos) : ecache[nfpidx].Coords(hidx, relpos);

                double BoundaryCheck(double relpos, int nfpidx, int hidx)
                {
                    Point2 v = GetNfpPoint(relpos, nfpidx, hidx);
                    Point2 d = NestGeo.Add(NestGeo.Sub(v, iv), startpos);
                    item.SetTranslation(d);
                    mergedPile.Add(item.TransformedShape());
                    NShape chull = NestGeo.ConvexHull(mergedPile);
                    mergedPile.RemoveAt(mergedPile.Count - 1);
                    return Config.Alignment == Alignment.DontAlign ? (Bin.Contains(chull) ? -1.0 : 1.0) : Bin.Overfit(chull);
                }

                double optRelpos = 0;
                int optNfp = 0;
                int optHole = -1;
                double bestScore = double.MaxValue;

                Config.BeforePacking?.Invoke(mergedPile, Items, remlist);

                for (int ch = 0; ch < ecache.Length; ch++)
                {
                    EdgeCache cache = ecache[ch];
                    OptResult mr = Optimize(cache.Corners(), ch, -1);
                    if (mr.Score < bestScore)
                    {
                        double miss = BoundaryCheck(mr.X, ch, -1);
                        if (miss <= 0)
                        {
                            bestScore = mr.Score;
                            optRelpos = mr.X;
                            optNfp = ch;
                            optHole = -1;
                        }
                        else
                        {
                            bestOverfit = Math.Min(miss, bestOverfit);
                        }
                    }

                    for (int hidx = 0; hidx < cache.HoleCount; ++hidx)
                    {
                        OptResult hmr = Optimize(cache.Corners(hidx), ch, hidx);
                        if (hmr.Score < bestScore)
                        {
                            double miss = BoundaryCheck(hmr.X, ch, hidx);
                            if (miss <= 0.0)
                            {
                                bestScore = hmr.Score;
                                optRelpos = hmr.X;
                                optNfp = ch;
                                optHole = hidx;
                            }
                            else
                            {
                                bestOverfit = Math.Min(miss, bestOverfit);
                            }
                        }
                    }
                }

                if (bestScore < globalScore)
                {
                    finalTr = NestGeo.Add(NestGeo.Sub(GetNfpPoint(optRelpos, optNfp, optHole), iv), startpos);
                    finalRot = initialRot + rot;
                    canPack = true;
                    globalScore = bestScore;
                }

                // 每个起点各自一份件的副本与一个 subplex 求解器（原版 TBB 并行，按下标收集，取第一个最小值）。
                OptResult Optimize(double[] corners, int ch, int hidx)
                {
                    var results = new OptResult[corners.Length];
                    void Run(int n)
                    {
                        var solver = new Subplex(maxIter, 1e-20);
                        NItem itemcpy = item.Clone();
                        double[] x = [corners[n]];
                        int code = solver.Optimize(
                            xs =>
                            {
                                Point2 v = GetNfpPoint(xs[0], ch, hidx);
                                itemcpy.SetTranslation(NestGeo.Add(NestGeo.Sub(v, iv), startpos));
                                return objfunc(itemcpy);
                            },
                            x,
                            [0.0],
                            [1.0],
                            out double minf);
                        results[n] = code == Subplex.InvalidArgs ? default : new OptResult { X = x[0], Score = minf };
                    }

                    if (Config.Parallel && corners.Length > 1)
                    {
                        Parallel.For(0, corners.Length, Run);
                    }
                    else
                    {
                        for (int n = 0; n < corners.Length; n++)
                        {
                            Run(n);
                        }
                    }

                    OptResult best = results[0];
                    for (int n = 1; n < results.Length; n++)
                    {
                        if (results[n].Score < best.Score)
                        {
                            best = results[n];
                        }
                    }

                    return best;
                }
            }

            item.SetTranslation(finalTr);
            item.SetRotation(finalRot);
        }

        if (canPack)
        {
            return new PackResult(item) { Score = globalScore };
        }

        return new PackResult(bestOverfit);
    }

    private void FinalAlign()
    {
        if (Bin.Kind == BinKind.Circle)
        {
            FinalAlignCircle(Bin.Circle);
        }
        else
        {
            FinalAlignBox(Bin.BoundingBox());
        }
    }

    private void FinalAlignCircle(NCircle cbin)
    {
        if (Items.Count == 0 || Config.Alignment == Alignment.DontAlign)
        {
            return;
        }

        var m = new List<NShape>(Items.Count);
        foreach (NItem item in Items)
        {
            m.Add(item.TransformedShape());
        }

        // 照原版：圆床最终对齐平移所有件（含固定件 / 虚拟件）。
        NCircle c = BoundingCircle(NestGeo.ConvexHull(m));
        Point2 d = NestGeo.Sub(cbin.Center, c.Center);
        foreach (NItem item in Items)
        {
            item.Translate(d);
        }
    }

    private void FinalAlignBox(NBox bbin)
    {
        if (Items.Count == 0 || Config.Alignment == Alignment.DontAlign)
        {
            return;
        }

        NBox bb = default;
        foreach (NItem item in Items)
        {
            if (!item.IsVirtObject)
            {
                bb = NBox.Merge(item.BoundingBox(), bb);
            }
        }

        Point2 ci = default;
        Point2 cb = default;
        switch (Config.Alignment)
        {
            case Alignment.Center:
                ci = bb.Center;
                cb = bbin.Center;
                break;
            case Alignment.BottomLeft:
                ci = bb.Min;
                cb = bbin.Min;
                break;
            case Alignment.BottomRight:
                ci = new Point2(bb.MaxX, bb.MinY);
                cb = new Point2(bbin.MaxX, bbin.MinY);
                break;
            case Alignment.TopLeft:
                ci = new Point2(bb.MinX, bb.MaxY);
                cb = new Point2(bbin.MinX, bbin.MaxY);
                break;
            case Alignment.TopRight:
                ci = bb.Max;
                cb = bbin.Max;
                break;
            case Alignment.UserDefined:
                ci = bb.Center;
                cb = Config.BestObjectPos;
                break;
            default:
                break;
        }

        Point2 d = NestGeo.Sub(cb, ci);

        var objs = new List<NShape>();
        var excludes = new List<NShape>();
        foreach (NItem item in Items)
        {
            if (item.IsFixed)
            {
                excludes.Add(item.TransformedShape());
            }
            else
            {
                objs.Add(item.TransformedShape());
            }
        }

        if (objs.Count == 0)
        {
            return;
        }

        if (excludes.Count > 0)
        {
            // 在固定件（排除区）的 NFP 内找一个位置，使堆中心最接近床中心。
            NShape hull = NestGeo.ConvexHull(objs);
            List<NShape> nfps = CalcNfp(hull, excludes, bbin);
            if (nfps.Count == 0)
            {
                return;
            }

            Point2 hullRef = NItem.MaxVsort(hull.Contour);
            Point2 diff = NestGeo.Sub(hullRef, NestGeo.Envelope(hull.Contour).Center);
            Point2 refAligned = NestGeo.Add(cb, diff);
            bool ok = false;
            foreach (NShape nfp in nfps)
            {
                if (NestGeo.WithinPoint(refAligned, nfp))
                {
                    ok = true;
                    break;
                }
            }

            if (!ok)
            {
                Point2 projected = NestGeo.ProjectionOnto(nfps, refAligned);
                d = NestGeo.Add(d, NestGeo.Sub(projected, refAligned));
            }
        }

        foreach (NItem item in Items)
        {
            if (!item.IsVirtObject)
            {
                item.Translate(d);
            }
        }
    }

    /// <summary>按起点方式把件对到（各边内缩 10 的）料箱包围盒。</summary>
    private void SetInitialPosition(NItem item)
    {
        NBox bb = item.BoundingBox();
        NBox bbin = Bin.BoundingBox();
        bbin.MaxX -= 10;
        bbin.MaxY -= 10;
        bbin.MinX += 10;
        bbin.MinY += 10;

        Point2 ci = default;
        Point2 cb = default;
        switch (Config.StartingPoint)
        {
            case Alignment.Center:
                ci = bb.Center;
                cb = bbin.Center;
                break;
            case Alignment.BottomLeft:
                ci = bb.Min;
                cb = bbin.Min;
                break;
            case Alignment.BottomRight:
                ci = new Point2(bb.MaxX, bb.MinY);
                cb = new Point2(bbin.MaxX, bbin.MinY);
                break;
            case Alignment.TopLeft:
                ci = new Point2(bb.MinX, bb.MaxY);
                cb = new Point2(bbin.MinX, bbin.MaxY);
                break;
            case Alignment.TopRight:
                ci = bb.Max;
                cb = bbin.Max;
                break;
            default:
                break;
        }

        item.Translate(NestGeo.Sub(cb, ci));
    }

    private void PlaceOutsideOfBin(NItem item)
    {
        NBox bb = item.BoundingBox();
        NBox binbb = Bin.BoundingBox();
        long dx = binbb.MaxX - bb.MaxX;
        long dy = binbb.MaxY - bb.MinY;
        item.Translate(new Point2(dx, dy));
    }

    /// <summary><c>minimizeCircle</c>：以包围盒中心为初值、对角线长为尺度，subplex（30 次、相对容差 1e-3）最小化到各顶点的最大距离。</summary>
    internal static NCircle BoundingCircle(NShape sh)
    {
        Point2[] ctr = sh.Contour;
        if (ctr.Length == 0)
        {
            return new NCircle(default, 0);
        }

        NBox bb = NestGeo.Envelope(ctr);
        Point2 capprx = bb.Center;
        double rapprx = NestGeo.Distance(bb.Min, bb.Max);

        var solver = new Subplex(30, 1e-3);
        double[] x = [0.0, 0.0];
        solver.Optimize(
            v =>
            {
                var centr = new Point2(NestGeo.RoundAway(capprx.X + rapprx * v[0]), NestGeo.RoundAway(capprx.Y + rapprx * v[1]));
                double m = double.NegativeInfinity;
                bool firstDist = true;
                foreach (Point2 p in ctr)
                {
                    double dist = NestGeo.Distance(p, centr);
                    if (firstDist || m < dist)
                    {
                        m = dist;
                        firstDist = false;
                    }
                }

                return m;
            },
            x,
            [-1.0, -1.0],
            [1.0, 1.0],
            out double r);

        var cc = new Point2(NestGeo.RoundAway(capprx.X + rapprx * x[0]), NestGeo.RoundAway(capprx.Y + rapprx * x[1]));
        return new NCircle(cc, r);
    }
}
