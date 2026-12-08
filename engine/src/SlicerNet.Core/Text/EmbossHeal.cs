using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Text;

/// <summary>
/// 文字 / SVG 形状的修复：自交、重复点、尖刺，逐函数翻译自 Lix〔Lix：Emboss.cpp 的 remove_when_spike、remove_spikes_in_duplicates、remove_bad、
/// divide_segments_for_close_point、heal_polygons、heal_expolygons、heal_dupl_inter 及其辅助、create_bounding_rect、remove_small_islands、remove_spikes 系列〕。
/// </summary>
/// <remarks>
/// 原版 std::sort 一律换成 <see cref="StableSort"/>：用到的排序或是按值去重（键相等即元素相等），或只影响集合（重复点的下标组），
/// 结果与原版相同；<c>divide_segments_for_close_point</c> 中同一线段上的插点在主方向坐标相等而另一坐标不同时，先后按点的次序，
/// 原版取决于 AABB 树的遍历次序与 libc++ 不稳定排序（只在这类平局上与原版不同，插入的点集相同）；近线查询用逐线判定代替 AABB 树，找到的线集合相同。
/// 原版在空形状上调用 <c>collect_duplicit_indices</c> 是未定义行为（读空数组首元素），这里返回空。
/// <c>remove_spikes</c> 与 <c>remove_small_islands</c> 在原版中由 REMOVE_SPIKES / REMOVE_SMALL_ISLANDS 宏关闭，这里照译以备后用，修复流程不调用。
/// </remarks>
internal static class EmbossHeal
{
    internal const double ShapeScale = 0.001;

    internal const uint MaxHealIterationOfText = 10;

    private static readonly Point2[] Pts2x2 = [new(0, 0), new(1, 0), new(1, 1), new(0, 1)];

    private static readonly Point2[] Pts3x3 = [new(-1, -1), new(1, -1), new(1, 1), new(-1, 1)];

    private static readonly SpikeDesc DuplicateSpikeDesc = new(1 / ShapeScale, 5.0);

    /// <summary>
    /// SimplifyPolygons（严格简单）+ CleanPolygons(1.415) 修自交，去掉不足 3 点的环；重复点各盖一个 3×3 方块后按填充规则求并，再 heal_expolygons。
    /// </summary>
    /// <param name="shape">输入环（任意方向，可自交）。</param>
    /// <param name="isNonZero">true 为 NonZero，否则 EvenOdd。</param>
    /// <param name="maxIteration">修复迭代上限（原版缺省 10）。</param>
    public static HealedExPolygons HealPolygons(List<List<Point2>> shape, bool isNonZero = true, uint maxIteration = 10)
    {
        ArgumentNullException.ThrowIfNull(shape);
        const double cleanDistance = 1.415; // 略大于 sqrt(2)
        C1.PolyFillType fillType = isNonZero ? C1.PolyFillType.pftNonZero : C1.PolyFillType.pftEvenOdd;

        List<List<C1.IntPoint>> paths = EmbossClipper.SimplifyPolygons(shape, fillType);
        paths = EmbossClipper.CleanPolygons(paths, cleanDistance);
        var polygons = new List<List<Point2>>(paths.Count);
        foreach (List<C1.IntPoint> path in paths)
        {
            if (path.Count >= 3)
            {
                polygons.Add(EmbossClipper.ToPoints(path));
            }
        }

        if (polygons.Count == 0)
        {
            return new HealedExPolygons([], false);
        }

        // 不删重复点，而是用 3×3 方块盖住每个重复点
        List<Point2> duplicits = EmbossGeometry.CollectDuplicates(EmbossGeometry.ToPoints(polygons));
        foreach (Point2 p in duplicits)
        {
            polygons.Add(Translated(Pts3x3, p));
        }

        List<ExPolygon> res = EmbossClipper.UnionEx(polygons, fillType);
        bool isHealed = HealExPolygons(res, maxIteration);
        return new HealedExPolygons(res, isHealed);
    }

    /// <summary>就地修复自交与重复点，返回是否完全修复。调用前应先 union_ex。</summary>
    public static bool HealExPolygons(List<ExPolygon> shape, uint maxIteration = 10)
    {
        ArgumentNullException.ThrowIfNull(shape);
        return HealDuplInter(shape, maxIteration);
    }

    /// <summary>交点取 floor 成整数点，排序去重。</summary>
    private static List<Point2> GetUniqueIntersections(List<IntersectionLines> intersections)
    {
        var result = new List<Point2>(intersections.Count);
        if (intersections.Count == 0)
        {
            return result;
        }

        foreach (IntersectionLines i in intersections)
        {
            result.Add(new Point2((long)Math.Floor(i.X), (long)Math.Floor(i.Y)));
        }

        Point2[] sorted = [.. result];
        StableSort.Sort<Point2>(sorted);
        result.Clear();
        foreach (Point2 p in sorted)
        {
            if (result.Count == 0 || result[^1] != p)
            {
                result.Add(p);
            }
        }

        return result;
    }

    /// <summary>孔含某点即收入（同一孔可因多个点重复收入，同原版）。</summary>
    private static List<List<Point2>> GetHolesWithPoints(List<List<Point2>> holes, List<Point2> points)
    {
        var result = new List<List<Point2>>();
        foreach (List<Point2> hole in holes)
        {
            foreach (Point2 p in points)
            {
                foreach (Point2 h in hole)
                {
                    if (p == h)
                    {
                        result.Add(hole);
                        break;
                    }
                }
            }
        }

        return result;
    }

    /// <summary>上一轮挖的孔又造成重复点 / 交点时，改为把这些孔并回形状。</summary>
    private static bool FillTroubleHoles(List<List<Point2>> holes, List<Point2> duplicates, List<Point2> intersections, ref List<ExPolygon> shape)
    {
        if (holes.Count == 0)
        {
            return false;
        }

        if (duplicates.Count == 0 && intersections.Count == 0)
        {
            return false;
        }

        List<List<Point2>> fill = GetHolesWithPoints(holes, duplicates);
        fill.AddRange(GetHolesWithPoints(holes, intersections));
        if (fill.Count == 0)
        {
            return false;
        }

        shape = EmbossClipper.UnionEx(shape, fill);
        return true;
    }

    private readonly record struct Duplicate(Point2 Point, List<uint> Indices);

    /// <summary>按坐标排序点号，收集重复坐标及其点号。</summary>
    private static List<Duplicate> CollectDuplicitIndices(List<ExPolygon> expoly)
    {
        List<Point2> pts = EmbossGeometry.ToPoints(expoly);
        var result = new List<Duplicate>();
        if (pts.Count == 0)
        {
            return result; // 原版此处为未定义行为
        }

        var idx = new uint[pts.Count];
        for (uint i = 0; i < idx.Length; i++)
        {
            idx[i] = i;
        }

        StableSort.Sort<uint>(idx, new IndexByPointComparer(pts));
        Point2 prev = pts[(int)idx[0]];
        for (int i = 1; i < idx.Length; i++)
        {
            uint index = idx[i];
            Point2 act = pts[(int)index];
            if (prev == act)
            {
                if (result.Count != 0 && result[^1].Point == act)
                {
                    result[^1].Indices.Add(index);
                }
                else
                {
                    result.Add(new Duplicate(act, [idx[i - 1], index]));
                }

                continue;
            }

            prev = act;
        }

        return result;
    }

    private static List<Point2> GetPoints(List<Duplicate> duplicateIndices)
    {
        var result = new List<Point2>(duplicateIndices.Count);
        foreach (Duplicate d in duplicateIndices)
        {
            result.Add(d.Point);
        }

        return result;
    }

    /// <summary>
    /// 每轮找重复点与交点；上轮的孔造成麻烦则并回，否则先去掉重复点处的尖刺，再在交点处挖 2×2、重复点处挖 3×3 的孔（diff_ex，不加安全外扩）。
    /// 迭代用尽仍未修好时，把有问题的多边形换成其包围框的方环。
    /// </summary>
    private static bool HealDuplInter(List<ExPolygon> shapeInOut, uint maxIteration)
    {
        if (shapeInOut.Count == 0)
        {
            return true;
        }

        EmbossGeometry.RemoveSameNeighbor(shapeInOut);
        List<ExPolygon> shape = shapeInOut;

        var holes = new List<List<Point2>>();
        bool healed = false;
        unchecked
        {
            // while (--max_iteration)：unsigned，0 时回绕
            while (--maxIteration != 0)
            {
                List<Duplicate> duplicateIndices = CollectDuplicitIndices(shape);
                List<IntersectionLines> intersections = EmbossGeometry.GetIntersections(shape);
                if (intersections.Count == 0 && duplicateIndices.Count == 0)
                {
                    healed = true;
                    break;
                }

                List<Point2> duplicatePoints = GetPoints(duplicateIndices);
                List<Point2> intersectionPoints = GetUniqueIntersections(intersections);
                if (FillTroubleHoles(holes, duplicatePoints, intersectionPoints, ref shape))
                {
                    holes.Clear();
                    continue;
                }

                holes.Clear();
                RemoveSpikesInDuplicates(shape, duplicatePoints);

                // 交点处挖 2×2 的孔
                foreach (Point2 p in intersectionPoints)
                {
                    holes.Add(Translated(Pts2x2, p));
                }

                // 重复点处挖 3×3 的孔
                foreach (Point2 p in duplicatePoints)
                {
                    holes.Add(Translated(Pts3x3, p));
                }

                shape = EmbossClipper.DiffEx(shape, holes);
            }
        }

        if (!healed)
        {
            healed = FinishPartial(shape);
        }

        if (!ReferenceEquals(shape, shapeInOut))
        {
            shapeInOut.Clear();
            shapeInOut.AddRange(shape);
        }

        return healed;
    }

    /// <summary>迭代用尽后的收尾：最后一轮恰好修好则为真；否则把含重复点或交点的多边形换成包围框方环，返回假。</summary>
    private static bool FinishPartial(List<ExPolygon> shape)
    {
        List<Duplicate> duplicates = CollectDuplicitIndices(shape);
        List<IntersectionLines> intersections = EmbossGeometry.GetIntersections(shape);
        if (duplicates.Count == 0 && intersections.Count == 0)
        {
            return true;
        }

        var ei = new ExPolygonsIndices(shape);
        var isHealed = new bool[shape.Count];
        Array.Fill(isHealed, true);
        foreach (Duplicate duplicate in duplicates)
        {
            foreach (uint i in duplicate.Indices)
            {
                isHealed[ei.Cvt(i).ExpolygonsIndex] = false;
            }
        }

        foreach (IntersectionLines intersection in intersections)
        {
            isHealed[ei.Cvt(intersection.LineIndex1).ExpolygonsIndex] = false;
            isHealed[ei.Cvt(intersection.LineIndex2).ExpolygonsIndex] = false;
        }

        for (int shapeIndex = 0; shapeIndex < shape.Count; shapeIndex++)
        {
            if (!isHealed[shapeIndex])
            {
                shape[shapeIndex] = CreateBoundingRect([shape[shapeIndex]]);
            }
        }

        return false;
    }

    /// <summary>包围框（各边不足 10 补到 10）外环减去内缩 10% 的方孔。</summary>
    internal static ExPolygon CreateBoundingRect(List<ExPolygon> shape)
    {
        EmbossBoundingBox bb = EmbossGeometry.GetExtents(shape);
        Point2 size = bb.Size;
        if (size.X < 10)
        {
            bb.Max = bb.Max with { X = bb.Max.X + 10 };
        }

        if (size.Y < 10)
        {
            bb.Max = bb.Max with { Y = bb.Max.Y + 10 };
        }

        List<Point2> rect = [bb.Min, new(bb.Max.X, bb.Min.Y), bb.Max, new(bb.Min.X, bb.Max.Y)]; // 逆时针
        Point2 s = bb.Size;
        // bb.size() * 0.1 调用 Point 的非 const 成员 operator*，经 Point(double, double) 构造，std::round 半数远离零
        var offset = new Point2(StdRound(s.X * 0.1), StdRound(s.Y * 0.1));
        List<Point2> hole =
        [
            new(bb.Min.X + offset.X, bb.Min.Y + offset.Y),
            new(bb.Min.X + offset.X, bb.Max.Y - offset.Y),
            new(bb.Max.X - offset.X, bb.Max.Y - offset.Y),
            new(bb.Max.X - offset.X, bb.Min.Y + offset.Y),
        ]; // 顺时针
        return new ExPolygon(rect, [hole]);
    }

    /// <summary>coord_t(std::round(x))：半数远离零（x − trunc(x) 精确，无 floor(x + 0.5) 的进位误差）。</summary>
    private static long StdRound(double x)
    {
        double t = Math.Truncate(x);
        if (Math.Abs(x - t) >= 0.5)
        {
            t += Math.Sign(x);
        }

        return (long)t;
    }

    /// <summary>删去面积小于下限的外轮廓与孔（原版宏关闭）。</summary>
    internal static void RemoveSmallIslands(List<ExPolygon> expolygons, double minimalArea)
    {
        if (expolygons.Count == 0)
        {
            return;
        }

        expolygons.RemoveAll(p => Area(p.Contour) < minimalArea);
        foreach (ExPolygon expoly in expolygons)
        {
            expoly.Holes.RemoveAll(p => -Area(p) < minimalArea);
        }
    }

    private static double Area(List<Point2> points)
    {
        double a = 0;
        if (points.Count >= 3)
        {
            double p1x = points[^1].X, p1y = points[^1].Y;
            foreach (Point2 p in points)
            {
                double p2x = p.X, p2y = p.Y;
                a += (p1x * p2y) - (p1y * p2x);
                p1x = p2x;
                p1y = p2y;
            }
        }

        return 0.5 * a;
    }

    internal static void RemoveBad(List<List<Point2>> polygons) => polygons.RemoveAll(p => p.Count < 3);

    /// <summary>删去外轮廓不足 3 点的多边形与不足 3 点的孔。</summary>
    internal static void RemoveBad(List<ExPolygon> expolygons)
    {
        expolygons.RemoveAll(p => p.Contour.Count < 3);
        foreach (ExPolygon e in expolygons)
        {
            RemoveBad(e.Holes);
        }
    }

    /// <summary>尖刺判据。cos_angle = |cos(2·atan2(像素尖刺长, 0.5))|，half_bevel = 削尖后宽度的一半。</summary>
    internal readonly struct SpikeDesc
    {
        public SpikeDesc(double bevelSize, double pixelSpikeLength = 6)
        {
            CosAngle = Math.Abs(Math.Cos(2.0 * Math.Atan2(pixelSpikeLength, .5)));
            HalfBevel = bevelSize / 2;
        }

        /// <summary>cos_angle：最大尖刺角的余弦。</summary>
        public double CosAngle { get; }

        /// <summary>half_bevel：削尖宽度的一半。</summary>
        public double HalfBevel { get; }
    }

    /// <summary>
    /// index 处为尖刺时削尖（两边都短则删点；一边短则把点移到另一边；否则移到 C 侧并在 A 侧加点）。删点时返回 true，可能留下 2 点的环。
    /// </summary>
    internal static bool RemoveWhenSpike(List<Point2> pts, int index, SpikeDesc spikeDesc)
    {
        Point2? add = null;
        bool doErase = false;
        int ptsSize = pts.Count;
        if (ptsSize < 3)
        {
            return false;
        }

        Point2 a = index == 0 ? pts[^1] : pts[index - 1];
        Point2 b = pts[index];
        Point2 c = index == ptsSize - 1 ? pts[0] : pts[index + 1];

        double bax = a.X - b.X, bay = a.Y - b.Y;
        double bcx = c.X - b.X, bcy = c.Y - b.Y;
        double dotProduct = (bax * bcx) + (bay * bcy);
        double baSizeSq = (bax * bax) + (bay * bay);
        double bcSizeSq = (bcx * bcx) + (bcy * bcy);
        double norm = Math.Sqrt(baSizeSq * bcSizeSq);
        double cosAngle = dotProduct / norm;

        // 小角的余弦接近 1
        if (cosAngle < spikeDesc.CosAngle)
        {
            return false; // 不是尖刺
        }

        if (cosAngle > 1.0)
        {
            cosAngle = 1.0;
        }

        double angle = Math.Acos(cosAngle);
        double wantedSize = spikeDesc.HalfBevel / Math.Cos(angle / 2.0);
        double wantedSizeSq = wantedSize * wantedSize;
        bool isBaShort = baSizeSq < wantedSizeSq;
        bool isBcShort = bcSizeSq < wantedSizeSq;

        if (isBaShort && isBcShort)
        {
            doErase = true; // 删去短尖刺
        }
        else if (isBaShort)
        {
            pts[index] = Side(b, bcx, bcy, bcSizeSq, wantedSize); // 移到 C 侧
        }
        else if (isBcShort)
        {
            pts[index] = Side(b, bax, bay, baSizeSq, wantedSize); // 移到 A 侧
        }
        else
        {
            // 移到 C 侧，并在 A 侧（之前）加点。原版的 b 是 pts[index] 的引用，a_side 在 B 移动之后求值，
            // 所以加的点以移动后的 B 为基点（照原版）
            pts[index] = Side(b, bcx, bcy, bcSizeSq, wantedSize);
            add = Side(pts[index], bax, bay, baSizeSq, wantedSize);
            if (add.Value == pts[index])
            {
                add = null;
                doErase = true;
            }
        }

        if (doErase)
        {
            pts.RemoveAt(index);
            return true;
        }

        if (add.HasValue)
        {
            pts.Insert(index, add.Value);
        }

        return false;
    }

    /// <summary>b + (wanted_size · v / |v|).cast&lt;coord_t&gt;()（逐分量截断）。</summary>
    private static Point2 Side(Point2 b, double vx, double vy, double sizeSq, double wantedSize)
    {
        double len = Math.Sqrt(sizeSq);
        double nx = vx / len, ny = vy / len;
        return new Point2(b.X + (long)(wantedSize * nx), b.Y + (long)(wantedSize * ny));
    }

    /// <summary>对外轮廓包围框含重复点的多边形，在各环的该点处削尖；有删点且留下不足 3 点的环时 remove_bad。</summary>
    internal static void RemoveSpikesInDuplicates(List<ExPolygon> expolygons, List<Point2> duplicates)
    {
        if (duplicates.Count == 0)
        {
            return;
        }

        bool existRemove = false;
        foreach (ExPolygon expolygon in expolygons)
        {
            EmbossBoundingBox bb = EmbossBoundingBox.Of(expolygon.Contour);
            foreach (Point2 d in duplicates)
            {
                if (!bb.Contains(d))
                {
                    continue;
                }

                existRemove |= Check(expolygon.Contour, d);
                foreach (List<Point2> hole in expolygon.Holes)
                {
                    existRemove |= Check(hole, d);
                }
            }
        }

        if (existRemove)
        {
            RemoveBad(expolygons);
        }

        static bool Check(List<Point2> pts, Point2 d)
        {
            bool exist = false;
            for (int i = 0; i < pts.Count; i++)
            {
                if (pts[i] != d)
                {
                    continue;
                }

                exist |= RemoveWhenSpike(pts, i, DuplicateSpikeDesc);
            }

            return exist && pts.Count < 3;
        }
    }

    /// <summary>先收集全部尖刺的处理（删点 / 移点 / 移点并加点），再从高下标到低下标施加（原版宏关闭）。</summary>
    internal static void RemoveSpikes(List<Point2> polygon, SpikeDesc spikeDesc)
    {
        int count = polygon.Count;
        if (count < 3)
        {
            return;
        }

        var heals = new List<SpikeHeal>();
        int ia = count - 2, ib = count - 1;
        for (int ic = 0; ic < count; ic++)
        {
            Point2 a = polygon[ia], b = polygon[ib], c = polygon[ic];
            int bIndex = ib;
            ia = ib;
            ib = ic;

            double bax = a.X - b.X, bay = a.Y - b.Y;
            double bcx = c.X - b.X, bcy = c.Y - b.Y;
            double dotProduct = (bax * bcx) + (bay * bcy);
            double baSizeSq = (bax * bax) + (bay * bay);
            double bcSizeSq = (bcx * bcx) + (bcy * bcy);
            double norm = Math.Sqrt(baSizeSq * bcSizeSq);
            double cosAngle = dotProduct / norm;
            if (cosAngle < spikeDesc.CosAngle)
            {
                continue;
            }

            if (cosAngle > 1.0)
            {
                cosAngle = 1.0;
            }

            if (cosAngle < -1.0)
            {
                cosAngle = -1.0;
            }

            double angle = Math.Acos(cosAngle);
            double wantedSize = spikeDesc.HalfBevel / Math.Cos(angle / 2.0);
            double wantedSizeSq = wantedSize * wantedSize;
            bool isBaShort = baSizeSq < wantedSizeSq;
            bool isBcShort = bcSizeSq < wantedSizeSq;
            if (isBaShort && isBcShort)
            {
                heals.Add(new SpikeHeal(SpikeHealType.Erase, bIndex, default, default));
            }
            else if (isBaShort)
            {
                heals.Add(new SpikeHeal(SpikeHealType.Move, bIndex, Side(b, bcx, bcy, bcSizeSq, wantedSize), default));
            }
            else if (isBcShort)
            {
                heals.Add(new SpikeHeal(SpikeHealType.Move, bIndex, Side(b, bax, bay, baSizeSq, wantedSize), default));
            }
            else
            {
                heals.Add(new SpikeHeal(SpikeHealType.Add, bIndex, Side(b, bax, bay, baSizeSq, wantedSize), Side(b, bcx, bcy, bcSizeSq, wantedSize)));
            }
        }

        if (heals.Count == 0)
        {
            return;
        }

        // 下标从高到低
        if (heals[0].Index == count - 1)
        {
            SpikeHeal first = heals[0];
            heals.RemoveAt(0);
            heals.Add(first);
        }

        heals.Reverse();
        foreach (SpikeHeal h in heals)
        {
            switch (h.Type)
            {
                case SpikeHealType.Add:
                    polygon[h.Index] = h.B;
                    polygon.Insert(h.Index + 1, h.AddPoint);
                    break;
                case SpikeHealType.Erase:
                    polygon.RemoveAt(h.Index);
                    break;
                case SpikeHealType.Move:
                    polygon[h.Index] = h.B;
                    break;
                default:
                    break;
            }
        }
    }

    internal static void RemoveSpikes(List<List<Point2>> polygons, SpikeDesc spikeDesc)
    {
        foreach (List<Point2> polygon in polygons)
        {
            RemoveSpikes(polygon, spikeDesc);
        }

        RemoveBad(polygons);
    }

    internal static void RemoveSpikes(List<ExPolygon> expolygons, SpikeDesc spikeDesc)
    {
        foreach (ExPolygon expolygon in expolygons)
        {
            RemoveSpikes(expolygon.Contour, spikeDesc);
            RemoveSpikes(expolygon.Holes, spikeDesc);
        }

        RemoveBad(expolygons);
    }

    private enum SpikeHealType
    {
        Add,
        Move,
        Erase,
    }

    private readonly record struct SpikeHeal(SpikeHealType Type, int Index, Point2 B, Point2 AddPoint);

    /// <summary>
    /// 点离某条（非相邻）线段的距离小于 distance 时在该线段上插入此点；返回是否有插点。
    /// 照原版：近线查询把 distance 当作距离平方的上限（all_lines_in_radius 的参数即平方距离）；环首点跳过的"前一条线"按环内点数 − 1 比较全局线号。
    /// </summary>
    public static bool DivideSegmentsForClosePoint(List<ExPolygon> expolygons, double distance)
    {
        ArgumentNullException.ThrowIfNull(expolygons);
        if (expolygons.Count == 0)
        {
            return false;
        }

        if (distance < 0.0)
        {
            return false;
        }

        EmbossGeometry.RemoveSameNeighbor(expolygons);

        var ids = new ExPolygonsIndices(expolygons);
        List<(Point2 A, Point2 B)> lines = EmbossGeometry.ToLines(expolygons);
        var divs = new List<(Point2 P, ulong Index)>();
        ulong pointIndex = 0;

        void CheckPoints(List<Point2> pts)
        {
            for (int pi = 0; pi < pts.Count; pi++)
            {
                Point2 p = pts[pi];
                for (int li = 0; li < lines.Count; li++)
                {
                    (Point2 la, Point2 lb) = lines[li];
                    if (EmbossGeometry.DistanceToSquared(la.X, la.Y, lb.X, lb.Y, p.X, p.Y) >= distance)
                    {
                        continue;
                    }

                    ulong index = (ulong)li;
                    if (index == pointIndex)
                    {
                        continue; // 跳过与点相邻的线
                    }

                    if (pi != 0)
                    {
                        if (index == unchecked(pointIndex - 1))
                        {
                            continue;
                        }
                    }
                    else if (index == unchecked((ulong)pts.Count - 1))
                    {
                        continue;
                    }

                    // 不重复线段端点
                    if (p == la || p == lb)
                    {
                        continue;
                    }

                    divs.Add((p, index));
                }

                ++pointIndex;
            }
        }

        foreach (ExPolygon expoly in expolygons)
        {
            CheckPoints(expoly.Contour);
            foreach (List<Point2> hole in expoly.Holes)
            {
                CheckPoints(hole);
            }
        }

        if (divs.Count == 0)
        {
            return false;
        }

        // 线号从大到小，插点不影响前面的下标
        (Point2 P, ulong Index)[] sorted = [.. divs];
        StableSort.Sort(sorted.AsSpan(), new DivIndexDescComparer());

        int it = 0;
        while (it < sorted.Length)
        {
            ulong index = sorted[it].Index;
            int it2 = it + 1;
            while (it2 < sorted.Length && sorted[it2].Index == index)
            {
                ++it2;
            }

            ExPolygonsIndex id = ids.Cvt((uint)index);
            ExPolygon expoly = expolygons[(int)id.ExpolygonsIndex];
            List<Point2> pts = id.IsContour ? expoly.Contour : expoly.Holes[(int)id.HoleIndex];
            int count = it2 - it;
            if (count == 1)
            {
                pts.Insert((int)id.PointIndex + 1, sorted[it].P);
                ++it;
            }
            else
            {
                var points = new Point2[count];
                for (int k = 0; it < it2; ++it, ++k)
                {
                    points[k] = sorted[it].P;
                }

                // 按线段方向的主轴排序
                (Point2 la, Point2 lb) = lines[(int)index];
                double dx = (double)lb.X - la.X, dy = (double)lb.Y - la.Y;
                bool axisX = Math.Abs(dx) > Math.Abs(dy);
                bool descending = (axisX ? dx : dy) < 0;
                StableSort.Sort<Point2>(points, new AxisComparer(axisX, descending));

                // 只用不重复的点
                var unique = new List<Point2>(count);
                foreach (Point2 q in points)
                {
                    if (unique.Count == 0 || unique[^1] != q)
                    {
                        unique.Add(q);
                    }
                }

                pts.InsertRange((int)id.PointIndex + 1, unique);
            }
        }

        return true;
    }

    private static List<Point2> Translated(Point2[] pts, Point2 p)
    {
        var result = new List<Point2>(pts.Length);
        foreach (Point2 q in pts)
        {
            result.Add(new Point2(q.X + p.X, q.Y + p.Y));
        }

        return result;
    }

    private sealed class IndexByPointComparer(List<Point2> pts) : IComparer<uint>
    {
        public int Compare(uint x, uint y) => pts[(int)x].CompareTo(pts[(int)y]);
    }

    private sealed class DivIndexDescComparer : IComparer<(Point2 P, ulong Index)>
    {
        public int Compare((Point2 P, ulong Index) x, (Point2 P, ulong Index) y) => y.Index.CompareTo(x.Index);
    }

    private sealed class AxisComparer(bool axisX, bool descending) : IComparer<Point2>
    {
        public int Compare(Point2 x, Point2 y)
        {
            long a = axisX ? x.X : x.Y, b = axisX ? y.X : y.Y;
            return descending ? b.CompareTo(a) : a.CompareTo(b);
        }
    }
}
