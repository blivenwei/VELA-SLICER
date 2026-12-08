using System;
using System.Collections.Generic;
using SlicerNet.Core.Arrange.Nest;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Arrange;

/// <summary>
/// 自动排样（Lix <c>Slic3r::arrangement</c>〔Lix Arrange.cpp / Arrange.hpp；libnest2d NFP 放置器 + 首次适配选择〕的直译）。
/// 用法同原版胶水层 model_arrange：<see cref="UpdateArrangeParams"/> → 选中件 <see cref="UpdateSelectedItemsInflation"/>、未选件 <see
/// cref="UpdateUnselectedItemsInflation"/>、
/// 需要时 <see cref="UpdateSelectedItemsAxisAlign"/> → 床取 <see cref="GetShrinkBedPoints"/> → <see cref="Arrange(IList{ArrangePolygon},
/// IReadOnlyList{ArrangePolygon}, IReadOnlyList{Point2}, ArrangeParams)"/>。
/// 坐标为 nm（Lix 对大幅面机型用 1e-5，本库不支持该档）。结果确定：并行处与原版相同，按下标收集。
/// </summary>
public static class Arrangement
{
    public const int Unarranged = -1;

    public const int BedShrinkSeqPrint = 5;

    public const int MaxNumPlates = FirstFitSelection.MaxNumPlates;

    public const double LargeCostToReject = FirstFitSelection.LargeCostToReject;

    public const int MaxOuterNozzleDiameter = 4;

    internal const double Epsilon = 1e-4;

    internal const double ScalingFactor = 0.000001;

    public const int FilamentHighTemp = 0;

    public const int FilamentLowTemp = 1;

    public const int FilamentHighLowCompatible = 2;

    public const int FilamentUndefine = 3;

    /// <summary><c>scaled(double)</c>：v / SCALING_FACTOR 向零截断。</summary>
    internal static long Scaled(double v) => (long)(v / ScalingFactor);

    /// <summary><c>scaled(float)</c>：原版模板以 float 做除法，再截断。</summary>
    internal static long Scaled(float v)
    {
        float q = v / (float)ScalingFactor;
        return (long)q;
    }

    /// <summary>
    /// 排样（<c>arrange(items, excludes, bed, params)</c>）。<paramref name="items"/> 中每个被放下的件改写 Translation / Rotation / BedIdx /
    /// ItemId；放不下的 BedIdx = <see cref="Unarranged"/>。
    /// <paramref name="excludes"/> 为盘上已有的固定件（按各自 BedIdx 预载），不改写。照原版，BedIdx &lt; 0 的固定件不被标为固定、也不作障碍，调用方须给出 ≥ 0 的盘号。
    /// </summary>
    public static void Arrange(IList<ArrangePolygon> items, IReadOnlyList<ArrangePolygon> excludes, ArrangeBed bed, ArrangeParams parameters)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(excludes);
        ArgumentNullException.ThrowIfNull(bed);
        ArgumentNullException.ThrowIfNull(parameters);

        var nitems = new List<NItem>(items.Count);
        var fixeditems = new List<NItem>(excludes.Count);
        for (int i = 0; i < items.Count; i++)
        {
            ProcessArrangeable(items[i], i, nitems);
        }

        for (int i = 0; i < excludes.Count; i++)
        {
            ProcessArrangeable(excludes[i], i, fixeditems);
        }

        foreach (NItem itm in fixeditems)
        {
            itm.Inflate(Scaled(-2.0 * Epsilon));
        }

        ArrangeCore(nitems, fixeditems, bed.ToNestBin(), bed.Kind is ArrangeBedKind.Box or ArrangeBedKind.Infinite, parameters);

        // 原版按 items[i] ↔ arrangables[i] 对位写回，点数 < 3 的件被跳过时会错位；这里按来源下标写回。
        foreach (NItem it in nitems)
        {
            ArrangePolygon ap = items[it.SourceIndex];
            ap.Translation = it.Translation;
            ap.Rotation = it.Rotation;
            ap.BedIdx = it.BinId;
            ap.ItemId = it.ItemIdValue;
        }
    }

    /// <summary>床以顶点给出：种类按 <see cref="ArrangeBed.FromPoints"/> 判定。</summary>
    public static void Arrange(IList<ArrangePolygon> items, IReadOnlyList<ArrangePolygon> excludes, IReadOnlyList<Point2> bed, ArrangeParams parameters)
    {
        ArgumentNullException.ThrowIfNull(bed);
        Arrange(items, excludes, ArrangeBed.FromPoints(bed), parameters);
    }

    /// <summary>无固定件。</summary>
    public static void Arrange(IList<ArrangePolygon> items, ArrangeBed bed, ArrangeParams parameters) => Arrange(items, [], bed, parameters);

    private static void ArrangeCore(List<NItem> shapes, List<NItem> excludes, NestBin bin, bool isBoxBin, ArrangeParams parameters)
    {
        // 件已按 inflation 外扩，执行器的最小距离置 0。
        ArrangeParams modParams = parameters.Clone();
        modParams.MinObjDistance = 0;

        var arranger = new AutoArranger(bin, modParams, parameters.ProgressInd, parameters.StopCondition);

        RemoveLargeItems(excludes, bin);

        if (excludes.Count > 0)
        {
            arranger.Preload(excludes);
        }

        var inp = new List<NItem>(shapes.Count + excludes.Count);
        inp.AddRange(shapes);
        inp.AddRange(excludes);

        // 以最小面积外接矩形的方向为初始旋转（只对凸包成立）；盒床上件太大时再找一个能装下的旋转。
        if (parameters.AllowRotations)
        {
            foreach (NItem itm in shapes)
            {
                itm.SetRotation(MinAreaBoundingBoxRotation(itm.TransformedShape()));

                if (isBoxBin)
                {
                    NBox bb = itm.BoundingBox();
                    if (bb.Width >= bin.Box.Width || bb.Height >= bin.Box.Height)
                    {
                        itm.Rotate(RotCalipers.FitIntoBoxRotation(itm.TransformedShape(), bin.Box));
                    }
                }
            }
        }

        arranger.Execute(inp);
        foreach (NItem itm in inp)
        {
            itm.SetInflation(0);
        }
    }

    /// <summary>已与 X 轴完全对齐时有理数除零，原版捕获后返回 0。</summary>
    private static double MinAreaBoundingBoxRotation(NShape sh)
    {
        try
        {
            return RotCalipers.MinAreaBoundingBoxRotation(sh);
        }
        catch (DivideByZeroException)
        {
            return 0.0;
        }
    }

    private static void RemoveLargeItems(List<NItem> items, NestBin bin)
    {
        var kept = new List<NItem>(items.Count);
        foreach (NItem it in items)
        {
            if (it.IsVirtObject || bin.Contains(it.TransformedShape()))
            {
                kept.Add(it);
            }
        }

        items.Clear();
        items.AddRange(kept);
    }

    /// <summary>只取外轮廓，逆时针则反向；点数 &lt; 3 跳过。热床温度取首层值。</summary>
    internal static void ProcessArrangeable(ArrangePolygon arrpoly, int sourceIndex, List<NItem> outp)
    {
        Point2[] src = arrpoly.Contour;
        var p = new Point2[src.Length];
        Array.Copy(src, p, src.Length);

        // Polygon::is_counter_clockwise = ClipperLib::Orientation（面积 ≥ 0）
        if (NestGeo.PathArea(p) >= 0)
        {
            Array.Reverse(p);
        }

        if (p.Length < 3)
        {
            return;
        }

        var item = new NItem(new NShape(p))
        {
            BinId = arrpoly.BedIdx,
            Priority = arrpoly.Priority,
            ItemIdValue = arrpoly.ItemId,
            ExtrudeIds = arrpoly.ExtrudeIds,
            ExtruderSet = SortedDistinct(arrpoly.ExtrudeIds),
            Height = arrpoly.Height,
            Name = arrpoly.Name,
            IsVirtObject = arrpoly.IsVirtObject,
            IsWipeTower = arrpoly.IsWipeTower,
            BedTemp = arrpoly.FirstBedTemp,
            PrintTemp = arrpoly.PrintTemp,
            VitrifyTemp = arrpoly.VitrifyTemp,
            FilamentTempType = arrpoly.FilamentTempType,
            SourceIndex = sourceIndex,
        };
        item.SetRotation(arrpoly.Rotation);
        item.SetTranslation(arrpoly.Translation);
        item.SetInflation(arrpoly.Inflation);
        outp.Add(item);
    }

    private static int[] SortedDistinct(int[] ids)
    {
        var set = new SortedSet<int>(ids);
        return [.. set];
    }

    /// <summary>同时有高温与低温耗材即不兼容（<c>Print::is_filaments_compatible</c>）。</summary>
    public static bool IsFilamentsCompatible(int typeA, int typeB)
    {
        bool high = typeA == FilamentHighTemp || typeB == FilamentHighTemp;
        bool low = typeA == FilamentLowTemp || typeB == FilamentLowTemp;
        return !(high && low);
    }

    public static int GetCompatibleFilamentType(IEnumerable<int> filamentTypes)
    {
        ArgumentNullException.ThrowIfNull(filamentTypes);
        bool high = false;
        bool low = false;
        foreach (int type in filamentTypes)
        {
            if (type == FilamentHighTemp)
            {
                high = true;
            }
            else if (type == FilamentLowTemp)
            {
                low = true;
            }
        }

        if (high && low)
        {
            return FilamentHighLowCompatible;
        }

        if (high)
        {
            return FilamentHighTemp;
        }

        return low ? FilamentLowTemp : FilamentHighLowCompatible;
    }

    /// <summary>
    /// <paramref name="skirtDistance"/> 为 <c>get_real_skirt_dist(config)</c>（mm，由调用方从配置算出）。
    /// 裙边距离加到床的内缩量上；逐件打印时再减去半个避让半径。
    /// </summary>
    public static void UpdateArrangeParams(ArrangeParams parameters, float skirtDistance)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.BrimSkirtDistance = skirtDistance;
        parameters.BedShrinkX += parameters.BrimSkirtDistance;
        parameters.BedShrinkY += parameters.BrimSkirtDistance;
        if (parameters.IsSeqPrint)
        {
            parameters.BedShrinkX -= parameters.ClearanceRadius / 2;
            parameters.BedShrinkY -= parameters.ClearanceRadius / 2;
        }
    }

    /// <summary>
    /// <paramref name="bedShape"/> 为 <c>get_bed_shape(config)</c>（nm，未内缩）。
    /// 逐件打印时按避让半径（或全矮件时按喷嘴外径 / 裙边偏移）抬高最小距离；外扩量 = 最小距离 / 2，否则（有树状支撑时）最大裙边宽 / 2，否则各件裙边宽；
    /// 再不超过"床与件包围盒尺寸差 − 5 nm"的一半。
    /// </summary>
    public static void UpdateSelectedItemsInflation(IList<ArrangePolygon> selected, IReadOnlyList<Point2> bedShape, ArrangeParams parameters)
    {
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(parameters);
        Point2[] bedpts = GetShrinkBedPoints(bedShape, parameters);
        (Point2 bedMin, Point2 bedMax) = PointsBoundingBox(bedpts);
        if (parameters.IsSeqPrint)
        {
            bool allObjectsAreShort = true;
            foreach (ArrangePolygon ap in selected)
            {
                if (!(ap.Height < parameters.NozzleHeight))
                {
                    allObjectsAreShort = false;
                    break;
                }
            }

            parameters.MinObjDistance = allObjectsAreShort
                ? Math.Max(parameters.MinObjDistance, Scaled(Math.Max(MaxOuterNozzleDiameter / 2.0f, parameters.ObjectSkirtOffset * 2) + 0.001))
                : Math.Max(parameters.MinObjDistance, Scaled(parameters.ClearanceRadius + 0.001)); // +0.001 mm 以免舍入使避让检查失败
        }

        double brimMax = 0;
        bool plateHasTreeSupport = false;
        foreach (ArrangePolygon ap in selected)
        {
            brimMax = Math.Max(brimMax, ap.BrimWidth);
            if (ap.HasTreeSupport)
            {
                plateHasTreeSupport = true;
            }
        }

        foreach (ArrangePolygon ap in selected)
        {
            // 1. 用户给了距离就用它；2. 有树状支撑时都用最大枝径；3. 否则各用自己的裙边宽。
            ap.Inflation = parameters.MinObjDistance != 0 ? parameters.MinObjDistance / 2 :
                plateHasTreeSupport ? Scaled(brimMax / 2) : Scaled(ap.BrimWidth);
            (Point2 apMin, Point2 apMax) = PointsBoundingBox(ap.Contour);
            long diffx = (bedMax.X - bedMin.X) - (apMax.X - apMin.X) - 5;
            long diffy = (bedMax.Y - bedMin.Y) - (apMax.Y - apMin.Y) - 5;
            if (diffx > 0 && diffy > 0)
            {
                long minDiff = Math.Min(diffx, diffy);
                ap.Inflation = Math.Min(minDiff / 2, ap.Inflation);
            }
        }
    }

    /// <summary>逐件打印时虚拟区先平移 (bed_shrink_x, bed_shrink_y)；实件外扩同选中件；虚拟区外扩 exclusion_gap（挤出标定区为 0）。</summary>
    public static void UpdateUnselectedItemsInflation(IList<ArrangePolygon> unselected, ArrangeParams parameters)
    {
        ArgumentNullException.ThrowIfNull(unselected);
        ArgumentNullException.ThrowIfNull(parameters);
        float exclusionGap = 1.0f;
        if (parameters.IsSeqPrint)
        {
            // 逐件打印时 bed_shrink_x 一般为 (−clearance_radius / 2 + 5)；+1 mm 让排除区别贴得太近。
            exclusionGap = Math.Max(exclusionGap, parameters.ClearanceRadius / 2 + parameters.BedShrinkX + 1.0f);
            foreach (ArrangePolygon region in unselected)
            {
                if (region.IsVirtObject)
                {
                    region.TranslatePoly(Scaled(parameters.BedShrinkX), Scaled(parameters.BedShrinkY));
                }
            }
        }

        // 屏蔽区只需外扩裙边宽，防止裙边长过去；挤出标定区可以被裙边覆盖，不外扩。
        foreach (ArrangePolygon ap in unselected)
        {
            double v = !ap.IsVirtObject
                ? (parameters.MinObjDistance == 0 ? Scaled(ap.BrimWidth) : parameters.MinObjDistance / 2)
                : (ap.IsExtrusionCaliObject ? 0 : exclusionGap / ScalingFactor);
            ap.Inflation = (long)v;
        }
    }

    /// <summary>开启"对齐 Y 轴"时，按变换后外轮廓的二阶矩求主轴方向，旋转使主轴对齐；两主轴接近（比值 &gt; 0.66）时不转。</summary>
    public static void UpdateSelectedItemsAxisAlign(IList<ArrangePolygon> selected, ArrangeParams parameters)
    {
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(parameters);
        if (!parameters.AlignToYAxis)
        {
            return;
        }

        foreach (ArrangePolygon ap in selected)
        {
            bool validResult = false;
            double angle = 0.0;
            Point2[] pts = ap.TransformedContour();
            int lpt = pts.Length;
            if (lpt == 0)
            {
                continue; // 原版对空轮廓取 back() 为未定义行为
            }

            double a00 = 0, a10 = 0, a01 = 0, a20 = 0, a11 = 0, a02 = 0, a30 = 0, a21 = 0, a12 = 0, a03 = 0;
            double xi1 = pts[^1].X;
            double yi1 = pts[^1].Y;
            double xi12 = xi1 * xi1;
            double yi12 = yi1 * yi1;

            for (int i = 0; i < lpt; i++)
            {
                double xi = pts[i].X;
                double yi = pts[i].Y;
                double xi2 = xi * xi;
                double yi2 = yi * yi;
                double dxy = xi1 * yi - xi * yi1;
                double xii1 = xi1 + xi;
                double yii1 = yi1 + yi;

                a00 += dxy;
                a10 += dxy * xii1;
                a01 += dxy * yii1;
                a20 += dxy * (xi1 * xii1 + xi2);
                a11 += dxy * (xi1 * (yii1 + yi1) + xi * (yii1 + yi));
                a02 += dxy * (yi1 * yii1 + yi2);
                a30 += dxy * xii1 * (xi12 + xi2);
                a03 += dxy * yii1 * (yi12 + yi2);
                a21 += dxy * (xi12 * (3 * yi1 + yi) + 2 * xi * xi1 * yii1 + xi2 * (yi1 + 3 * yi));
                a12 += dxy * (yi12 * (3 * xi1 + xi) + 2 * yi * yi1 * xii1 + yi2 * (xi1 + 3 * xi));
                xi1 = xi;
                yi1 = yi;
                xi12 = xi2;
                yi12 = yi2;
            }

            if (Math.Abs(a00) > Epsilon)
            {
                double db12, db16, db112, db124;
                if (a00 > 0)
                {
                    db12 = 0.5;
                    db16 = 0.16666666666666666666666666666667;
                    db112 = 0.083333333333333333333333333333333;
                    db124 = 0.041666666666666666666666666666667;
                }
                else
                {
                    db12 = -0.5;
                    db16 = -0.16666666666666666666666666666667;
                    db112 = -0.083333333333333333333333333333333;
                    db124 = -0.041666666666666666666666666666667;
                }

                // 原版另算三阶矩 m30、m21、m12、m03，未使用，略去。
                double m00 = a00 * db12;
                double m10 = a10 * db16;
                double m01 = a01 * db16;
                double m20 = a20 * db112;
                double m11 = a11 * db124;
                double m02 = a02 * db112;

                double cx = m10 / m00;
                double cy = m01 / m00;

                double a = m20 / m00 - cx * cx;
                double b = m11 / m00 - cx * cy;
                double c = m02 / m00 - cy * cy;

                // a 与 c 接近时没有主轴，不转；比值不大于 1。
                double ratio = Math.Abs(a) > Math.Abs(c) ? Math.Abs(c / a) :
                    Math.Abs(c) > 0 ? Math.Abs(a / c) : 0;
                if (ratio > 0.66)
                {
                    validResult = false;
                }
                else
                {
                    angle = Math.Atan2(2 * b, a - c) / 2;
                    angle = Math.PI / 2 - angle;

                    // 角度接近 ±π 即已竖直，不转。
                    if (Math.Abs(Math.Abs(angle) - Math.PI) < 0.01)
                    {
                        angle = 0;
                    }

                    validResult = true;
                }
            }

            if (validResult)
            {
                ap.Rotation += angle;
            }
        }
    }

    /// <summary>
    /// 床顶点各向床包围盒中心移动 bed_shrink_x / bed_shrink_y（先 X 后 Y，Y 用 X 移动后的中心）。
    /// <paramref name="bedShape"/> 为 <c>get_bed_shape(config)</c>（nm）；空时照原版抛异常（空点集的包围盒）。
    /// </summary>
    public static Point2[] GetShrinkBedPoints(IReadOnlyList<Point2> bedShape, ArrangeParams parameters)
    {
        ArgumentNullException.ThrowIfNull(bedShape);
        ArgumentNullException.ThrowIfNull(parameters);
        var bedpts = new Point2[bedShape.Count];
        for (int i = 0; i < bedpts.Length; i++)
        {
            bedpts[i] = bedShape[i];
        }

        Shrink(bedpts, Scaled(parameters.BedShrinkX), 0);
        Shrink(bedpts, Scaled(parameters.BedShrinkY), 1);
        return bedpts;

        static void Shrink(Point2[] pts, double dist, int direction)
        {
            (Point2 mn, Point2 mx) = PointsBoundingBox(pts);
            long c = direction == 0 ? (mn.X + mx.X) / 2 : (mn.Y + mx.Y) / 2;
            for (int i = 0; i < pts.Length; i++)
            {
                Point2 pt = pts[i];
                long v = direction == 0 ? pt.X : pt.Y;
                int sgn = c - v >= 0 ? 1 : -1;
                long nv = (long)(v + dist * sgn);
                pts[i] = direction == 0 ? new Point2(nv, pt.Y) : new Point2(pt.X, nv);
            }
        }
    }

    internal static (Point2 Min, Point2 Max) PointsBoundingBox(IReadOnlyList<Point2> pts)
    {
        if (pts.Count == 0)
        {
            throw new ArgumentException("Empty point set supplied to BoundingBoxBase constructor", nameof(pts));
        }

        long minX = pts[0].X;
        long minY = pts[0].Y;
        long maxX = minX;
        long maxY = minY;
        for (int i = 1; i < pts.Count; i++)
        {
            Point2 p = pts[i];
            minX = Math.Min(minX, p.X);
            minY = Math.Min(minY, p.Y);
            maxX = Math.Max(maxX, p.X);
            maxY = Math.Max(maxY, p.Y);
        }

        return (new Point2(minX, minY), new Point2(maxX, maxY));
    }

    internal static double PolygonArea(IReadOnlyList<Point2> points)
    {
        double a = 0.0;
        if (points.Count >= 3)
        {
            Point2 p1 = points[^1];
            foreach (Point2 p2 in points)
            {
                a += ((double)p1.X * p2.Y) - ((double)p1.Y * p2.X);
                p1 = p2;
            }
        }

        return 0.5 * a;
    }
}
