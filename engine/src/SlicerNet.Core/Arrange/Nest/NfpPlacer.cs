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

    internal PlacerConfig Clone() => (PlacerConfig)MemberwiseClone();
}

/// <summary>一次试放的结果：放得下时的位姿、外扩与得分。件本身不改，接受时才写回（<see cref="NfpPlacer.Accept"/>）。</summary>
internal sealed class PackResult
{
    internal NItem? Item { get; init; }

    internal Point2 Move { get; init; }

    internal double Rot { get; init; }

    internal long Inflation { get; init; }

    internal bool UseRawShape { get; init; }

    internal long ExpectedInflation { get; init; }

    /// <summary>得分，越小越好；放不下时为负。</summary>
    internal double Score { get; init; } = -1.11;

    internal bool Ok => Item is not null;
}

/// <summary>多边形周长上的相对位置 → 坐标（<c>EdgeCache</c>）。首末顶点不同时含闭合边；每条边的方向角与其 cos / sin 预先算好。单点形状的各处都是该点。</summary>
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
        internal Point2 First;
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
        int m = ring.Length < 2 ? 0 : ring[0] == ring[^1] ? ring.Length - 1 : ring.Length;
        var c = new ContourCache
        {
            EdgeFirst = new Point2[m],
            Cos = new double[m],
            Sin = new double[m],
            Distances = new double[m],
            First = ring.Length > 0 ? ring[0] : default,
        };
        for (int i = 0; i < m; i++)
        {
            Point2 a = ring[i];
            Point2 b = ring[(i + 1) % ring.Length];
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

    internal double[] Corners() => Corners(_contour);

    internal double[] Corners(int hidx) => Corners(_holes[hidx]);

    private double[] Corners(ContourCache c)
    {
        if (c.Corners is not null)
        {
            return c.Corners;
        }

        int n = c.Distances.Length;
        var corners = new List<double> { 0.0 };
        if (n > 0 && c.FullDistance > 0)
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
        if (distances.Length == 0 || cache.FullDistance <= 0)
        {
            return cache.First;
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

    /// <summary>盘上没有零件：只有塔、排除区之类的虚拟件。预载的真实固定件算零件。</summary>
    internal bool IsEmpty => !Items.Exists(static i => !i.IsVirtObject);

    internal PackResult Pack(NItem item, List<NItem>? remaining = null) => TryPack(item, remaining);

    internal void Accept(PackResult r)
    {
        if (r.Ok)
        {
            NItem it = r.Item!;
            it.SetInflation(r.Inflation);
            it.SetTranslation(r.Move);
            it.SetRotation(r.Rot);
            it.SetRawShape(r.UseRawShape, r.ExpectedInflation);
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

    /// <summary>件参考点（最上最右的顶点）的可行域：床内拟合矩形减去相对已放各件的 NFP（逐件并行，按下标收集）。件间按各自算间距用的形状，盘边按件现在的外扩。</summary>
    private List<NShape> CalcNfp(NItem trsh, in NBox bed)
    {
        trsh.WarmCaches();
        foreach (NItem itm in Items)
        {
            itm.SpacingShape();
        }

        var nfps = new NShape[Items.Count];
        NShape orbiting = trsh.SpacingShape();

        // NFP 跟的是算间距用的形状的参考点，换算到件现在的参考点。
        Point2 offset = trsh.UseRawShape ? NestGeo.Sub(trsh.ReferenceVertex(), Nfp.RightmostUpVertex(orbiting)) : default;
        void One(int n)
        {
            NShape nfp = Nfp.Around(Items[n].SpacingShape(), orbiting);
            nfps[n] = offset == default ? nfp : NestGeo.Translate(nfp, offset);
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

        return Nfp.Feasible(bed, trsh.TransformedShape(), nfps);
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

    /// <summary>对件的每个（角度，外扩）求可行域，从可行域边界的各顶点出发优化目标函数，取得分最小的位置。件的位姿与外扩在返回前恢复。</summary>
    private PackResult TryPack(NItem item, List<NItem>? remaining)
    {
        List<NItem> remlist = remaining ?? [];
        Point2 initialTr = item.Translation;
        double initialRot = item.Rotation;
        long initialInflation = item.Inflation;
        NBox binbb = Bin.BoundingBox();
        Func<NItem, double> objfunc = Config.ObjectFunction ?? DefaultObjective(binbb);
        int maxIter = (int)MathF.Floor(1000 * Config.Accuracy);
        var mergedPile = new List<NShape>(_mergedPile);
        PackResult? best = null;
        try
        {
            foreach ((double rot, long inflation) in item.AllowedRotations)
            {
                item.SetInflation(inflation);
                item.SetTranslation(initialTr);
                item.SetRotation(initialRot + rot);
                item.SetRawShape(inflation == 0 && initialInflation > 0, initialInflation);
                PlaceOutsideOfBin(item);
                List<NShape> nfps = CalcNfp(item, binbb);
                if (nfps.Count == 0)
                {
                    continue;
                }

                Point2 iv = item.ReferenceVertex();
                Point2 startpos = item.Translation;
                var ecache = new EdgeCache[nfps.Count];
                for (int k = 0; k < ecache.Length; k++)
                {
                    ecache[k] = new EdgeCache(nfps[k]) { Accuracy = Config.Accuracy };
                }

                Point2 TranslationAt(double relpos, int ch, int hidx)
                {
                    Point2 v = hidx < 0 ? ecache[ch].Coords(relpos) : ecache[ch].Coords(hidx, relpos);
                    return NestGeo.Add(NestGeo.Sub(v, iv), startpos);
                }

                Config.BeforePacking?.Invoke(mergedPile, Items, remlist);

                double bestScore = double.MaxValue;
                Point2 bestTr = default;
                for (int ch = 0; ch < ecache.Length; ch++)
                {
                    for (int hidx = -1; hidx < ecache[ch].HoleCount; hidx++)
                    {
                        OptResult mr = Optimize(hidx < 0 ? ecache[ch].Corners() : ecache[ch].Corners(hidx), ch, hidx);
                        if (mr.Score < bestScore)
                        {
                            bestScore = mr.Score;
                            bestTr = TranslationAt(mr.X, ch, hidx);
                        }
                    }
                }

                if (bestScore < (best?.Score ?? double.MaxValue))
                {
                    best = new PackResult
                    {
                        Item = item,
                        Move = bestTr,
                        Rot = initialRot + rot,
                        Inflation = inflation,
                        UseRawShape = item.UseRawShape,
                        ExpectedInflation = initialInflation,
                        Score = bestScore,
                    };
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
                                itemcpy.SetTranslation(TranslationAt(xs[0], ch, hidx));
                                return objfunc(itemcpy);
                            },
                            x,
                            [0.0],
                            [1.0],
                            out double minf);
                        results[n] = code == Subplex.InvalidArgs ? new OptResult { X = corners[n], Score = double.MaxValue } : new OptResult { X = x[0], Score = minf };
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

                    OptResult first = results[0];
                    for (int n = 1; n < results.Length; n++)
                    {
                        if (results[n].Score < first.Score)
                        {
                            first = results[n];
                        }
                    }

                    return first;
                }
            }
        }
        finally
        {
            item.SetInflation(initialInflation);
            item.SetTranslation(initialTr);
            item.SetRotation(initialRot);
            item.SetRawShape(false, 0);
        }

        return best ?? new PackResult();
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

    /// <summary>把可动的件整堆平移，使其凸包的对齐点最接近料箱的对齐点，且不碰固定件、不出料箱。找不到位置时不动。</summary>
    private void FinalAlignBox(NBox bbin)
    {
        if (Config.Alignment == Alignment.DontAlign)
        {
            return;
        }

        var moving = new List<NItem>();
        var bedShapes = new List<NShape>();
        var spacingShapes = new List<NShape>();
        var excludes = new List<NShape>();
        foreach (NItem item in Items)
        {
            if (item.IsFixed)
            {
                excludes.Add(item.TransformedShape());
            }
            else
            {
                bedShapes.Add(item.TransformedShape());
                spacingShapes.Add(item.SpacingShape());
                if (!item.IsVirtObject)
                {
                    moving.Add(item);
                }
            }
        }

        if (moving.Count == 0)
        {
            return;
        }

        NShape hull = NestGeo.ConvexHull(bedShapes);
        NShape spacingHull = NestGeo.ConvexHull(spacingShapes);
        NBox bb = NestGeo.Envelope(hull.Contour);
        (Point2 from, Point2 to) = Config.Alignment switch
        {
            Alignment.BottomLeft => (bb.Min, bbin.Min),
            Alignment.BottomRight => (new Point2(bb.MaxX, bb.MinY), new Point2(bbin.MaxX, bbin.MinY)),
            Alignment.TopLeft => (new Point2(bb.MinX, bb.MaxY), new Point2(bbin.MinX, bbin.MaxY)),
            Alignment.TopRight => (bb.Max, bbin.Max),
            Alignment.UserDefined => (bb.Center, Config.BestObjectPos),
            _ => (bb.Center, bbin.Center),
        };

        Point2 hullRef = Nfp.RightmostUpVertex(hull);
        Point2 offset = NestGeo.Sub(hullRef, Nfp.RightmostUpVertex(spacingHull));
        var nfps = new NShape[excludes.Count];
        for (int n = 0; n < nfps.Length; n++)
        {
            nfps[n] = NestGeo.Translate(Nfp.Around(excludes[n], spacingHull), offset);
        }

        List<NShape> feasible = Nfp.Feasible(bbin, hull, nfps);
        if (feasible.Count == 0)
        {
            return;
        }

        Point2 aligned = NestGeo.Add(hullRef, NestGeo.Sub(to, from));
        Point2 target = aligned;
        if (!feasible.Exists(s => NestGeo.WithinPoint(aligned, s)))
        {
            target = feasible is [{ Contour.Length: 1 } point] ? point.Contour[0] : NestGeo.ProjectionOnto(feasible, aligned);
        }

        Point2 d = NestGeo.Sub(target, hullRef);
        foreach (NItem item in moving)
        {
            item.Translate(d);
        }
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
