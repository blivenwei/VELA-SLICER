using System;
using System.Collections.Generic;
using SlicerNet.Core.Arrange.Nest;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Arrange;

/// <summary>
/// 自动排样：NFP 放置器 + 首次适配选择（出处见 D-ARR-002）。
/// 用法：<see cref="UpdateArrangeParams"/> → 选中件 <see cref="UpdateSelectedItemsInflation"/>、未选件 <see cref="UpdateUnselectedItemsInflation"/>
/// → 床取 <see cref="GetShrinkBedPoints"/> → <see cref="Arrange(IList{ArrangePolygon}, IReadOnlyList{ArrangePolygon}, IReadOnlyList{Point2}, ArrangeParams)"/>。
/// 坐标为 nm。结果确定：并行处按下标收集。
/// </summary>
public static class Arrangement
{
    public const int Unarranged = -1;

    public const int MaxNumPlates = FirstFitSelection.MaxNumPlates;

    public const double LargeCostToReject = FirstFitSelection.LargeCostToReject;

    /// <summary>喷嘴外半径（mm）：逐件打印且所有件都比喷嘴矮时的件距。</summary>
    public const int MaxOuterNozzleRadius = 4;

    /// <summary>每件的外扩下限（nm）。</summary>
    public const long MinSeparation = 1_000_000;

    /// <summary>逐件打印时排完的件超出盘边不到这么多（nm）就拉回来：外扩的取整误差有几微米。</summary>
    private const long EdgeClampMax = 50_000;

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

        ArrangeCore(items, nitems, fixeditems, bed.ToNestBin(), bed.Kind is ArrangeBedKind.Box or ArrangeBedKind.Infinite, parameters);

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

    /// <summary>件与别的件算间距时用的外扩。</summary>
    private static long SpacingInflation(NItem it) => it.UseRawShape ? it.ExpectedInflation : it.Inflation;

    /// <summary>床以顶点给出：种类按 <see cref="ArrangeBed.FromPoints"/> 判定。</summary>
    public static void Arrange(IList<ArrangePolygon> items, IReadOnlyList<ArrangePolygon> excludes, IReadOnlyList<Point2> bed, ArrangeParams parameters)
    {
        ArgumentNullException.ThrowIfNull(bed);
        Arrange(items, excludes, ArrangeBed.FromPoints(bed), parameters);
    }

    /// <summary>无固定件。</summary>
    public static void Arrange(IList<ArrangePolygon> items, ArrangeBed bed, ArrangeParams parameters) => Arrange(items, [], bed, parameters);

    private static void ArrangeCore(IList<ArrangePolygon> items, List<NItem> shapes, List<NItem> excludes, NestBin bin, bool isBoxBin, ArrangeParams parameters)
    {
        // 件已按 inflation 外扩，执行器的最小距离置 0。
        ArrangeParams modParams = parameters.Clone();
        modParams.MinObjDistance = 0;

        var arranger = new AutoArranger(bin, modParams, parameters.ProgressInd, parameters.StopCondition);

        if (isBoxBin)
        {
            foreach (NItem itm in shapes)
            {
                itm.AllowedRotations = CandidateRotations(itm, bin.Box, parameters);
            }
        }

        if (excludes.Count > 0)
        {
            arranger.Preload(excludes);
        }

        var inp = new List<NItem>(shapes.Count + excludes.Count);
        inp.AddRange(shapes);
        inp.AddRange(excludes);
        arranger.Execute(inp);
        foreach (NItem itm in shapes)
        {
            items[itm.SourceIndex].Inflation = SpacingInflation(itm);
            itm.SetInflation(0);
        }

        if (isBoxBin && parameters.IsSeqPrint)
        {
            ClampToPlate(shapes, bin.Box, parameters.MinObjDistance / 2);
        }
    }

    /// <summary>
    /// 盒床上每件依次试的角度与外扩。许旋转时：长边斜着的件试 0、摆正角及其后每 45°，已正的件试 0 / 45 / 90 / 135°；不许旋转时只试 0，放不进盘的加摆正角；
    /// 要求对齐 Y 轴时长边转到 Y。按层打印的件放得下但外扩放不下时减小外扩；逐件打印时盘已按件距放大，外扩不减。都放不进时返回空，件判为放不下。
    /// </summary>
    private static (double Angle, long Inflation)[] CandidateRotations(NItem itm, in NBox bin, ArrangeParams parameters)
    {
        // 盘与件都按不带外扩的尺寸比。
        long binWidth = bin.Width + (2 * Scaled(parameters.BedShrinkX));
        long binHeight = bin.Height + (2 * Scaled(parameters.BedShrinkY));
        if (parameters.IsSeqPrint)
        {
            binWidth -= parameters.MinObjDistance;
            binHeight -= parameters.MinObjDistance;
        }

        long original = itm.Inflation;
        NShape Turned(double angle) => NestGeo.Rotate(itm.RawShape, itm.Rotation + angle);
        NBox bb = itm.BoundingBox();
        List<double> angles = [0.0];
        if (parameters.AllowRotations)
        {
            double angle = MinAreaBoundingBox(Turned(0)) is { } box ? box.AngleToX() : 0.0;
            angles = Math.Abs(angle) < Epsilon
                ? [0.0, Math.PI * 0.25, Math.PI * 0.5, Math.PI * 0.75]
                : [0.0, angle, angle + (Math.PI * 0.25), angle + (Math.PI * 0.5), angle + (Math.PI * 0.75)];
        }
        else if (bb.Width - (2 * original) > binWidth || bb.Height - (2 * original) > binHeight)
        {
            angles.Add(MinAreaBoundingBox(Turned(0)) is { } box ? box.AngleToX() : 0.0);
        }
        else if (parameters.AlignToYAxis && MinAreaBoundingBox(Turned(0)) is { } box && (box.Width > box.Height * 1.1 || box.Height > box.Width * 1.1))
        {
            double angle = box.AngleToX() + (Math.PI / 2);
            angles = Math.Abs(angle) > Epsilon ? [angle, 0.0] : [0.0];
        }

        var candidates = new List<(double Angle, long Inflation)>(angles.Count);
        foreach (double angle in angles)
        {
            NShape shape = Turned(angle);
            NBox box = NestGeo.Envelope(shape.Contour);
            long inflation = original;
            if (parameters.IsSeqPrint)
            {
                if (box.Width > binWidth + 1 || box.Height > binHeight + 1)
                {
                    continue;
                }
            }
            else
            {
                inflation = Math.Min(original, Math.Min(binWidth - box.Width, binHeight - box.Height) / 2);
                if (inflation > 0 && inflation < original)
                {
                    NBox inflated = NestGeo.Envelope(NestGeo.Offset(shape, inflation).Contour);
                    long over = Math.Max(inflated.Width - binWidth, inflated.Height - binHeight);
                    if (over > 1)
                    {
                        inflation -= over;
                    }
                }

                if (inflation >= 0 && parameters.BedShrinkX < 0)
                {
                    inflation = Math.Max(inflation, Scaled(-parameters.BedShrinkX));
                }
            }

            if (inflation >= 0)
            {
                candidates.Add((angle, inflation));
            }
        }

        return [.. candidates];
    }

    /// <summary>
    /// 件本身轮廓的最小面积外接矩形；有理数除零时为 null，按已经摆正处理。不能用外扩后的轮廓：外扩取整后几乎共线的点使它不再严格凸，
    /// 旋转卡壳会给出比件还窄的矩形，圆弧轮廓的件就摆不正。
    /// </summary>
    private static RotCalipers.RotatedBox? MinAreaBoundingBox(NShape outline)
    {
        try
        {
            return RotCalipers.MinAreaBoundingBox(outline);
        }
        catch (DivideByZeroException)
        {
            return null;
        }
    }

    /// <summary>逐件打印的盘每边放大了 <paramref name="grown"/>：件贴着放大后的盘边放，外扩的取整误差会让件自己越出真实盘边几微米，这里拉回来。</summary>
    private static void ClampToPlate(List<NItem> shapes, in NBox bin, long grown)
    {
        long minX = bin.MinX + grown, minY = bin.MinY + grown, maxX = bin.MaxX - grown, maxY = bin.MaxY - grown;
        foreach (NItem itm in shapes)
        {
            if (itm.BinId < 0)
            {
                continue;
            }

            NBox bb = itm.BoundingBox();
            var d = new Point2(Correction(bb.MinX, bb.MaxX, minX, maxX), Correction(bb.MinY, bb.MaxY, minY, maxY));
            if (d != default)
            {
                itm.Translate(d);
            }
        }

        static long Correction(long lo, long hi, long min, long max) =>
            min - lo is > 0 and <= EdgeClampMax ? min - lo : hi - max is > 0 and <= EdgeClampMax ? max - hi : 0;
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
            MaterialSet = arrpoly.MaterialSet(),
            Height = arrpoly.Height,
            Name = arrpoly.Name,
            IsVirtObject = arrpoly.IsVirtObject,
            IsWipeTower = arrpoly.IsWipeTower,
            IsExtrusionCaliObject = arrpoly.IsExtrusionCaliObject,
            BedTemp = arrpoly.FirstBedTemp,
            PrintTemp = arrpoly.PrintTemp,
            VitrifyTemp = arrpoly.VitrifyTemp,
            FilamentTempType = arrpoly.FilamentTempType,
            SourceIndex = sourceIndex,
        };
        item.SetRotation(arrpoly.Rotation);
        item.SetTranslation(arrpoly.Translation);
        item.SetInflation(Math.Max(arrpoly.Inflation, MinSeparation));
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
    /// <paramref name="skirtDistance"/>（mm）为逐件裙边占的宽度，没有逐件裙边时为 0：加到盘的内缩量上。逐件打印时把最小件距抬到避让半径
    /// （所有件都比喷嘴矮时为喷嘴外半径），有裙边时再加裙边，且相邻两件的裙边不重叠，也不小于切片避让检查要的件距。
    /// <paramref name="parts"/> 为盘上全部的件（待排的与已有的，真实高度）。
    /// </summary>
    public static void UpdateArrangeParams(ArrangeParams parameters, float skirtDistance, IEnumerable<ArrangePolygon> parts)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.BrimSkirtDistance = skirtDistance;
        parameters.BedShrinkX += skirtDistance;
        parameters.BedShrinkY += skirtDistance;
        if (!parameters.IsSeqPrint)
        {
            return;
        }

        bool allShort = AllShort(parameters, parts);

        // +0.001 mm 以免舍入使避让检查失败。
        parameters.MinObjDistance = Math.Max(parameters.MinObjDistance, Scaled((allShort ? MaxOuterNozzleRadius : parameters.ClearanceRadius) + 0.001));
        if (skirtDistance > 0)
        {
            long skirt = Scaled(skirtDistance + 0.001);
            parameters.MinObjDistance = Math.Max(parameters.MinObjDistance, skirt) + skirt;
        }

        if (parameters.ObjectSkirtOffset > 0)
        {
            parameters.MinObjDistance = Math.Max(parameters.MinObjDistance,
                Scaled((allShort ? 0 : parameters.ClearanceRadius) + (2 * parameters.ObjectSkirtOffset) + 0.001));
        }
    }

    /// <summary>逐件打印时所有件是否都比喷嘴矮：喷嘴以上的部件碰不到它们，件距只要让开喷嘴。</summary>
    internal static bool AllShort(ArrangeParams parameters, IEnumerable<ArrangePolygon> parts)
    {
        foreach (ArrangePolygon ap in parts)
        {
            if (!ap.IsVirtObject && ap.Height >= parameters.NozzleHeight)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 待排件的外扩：指定了件距时为件距的一半；否则有树状支撑时都用最大边宽的一半；否则各用自己的边宽。没有指定件距时不小于
    /// <see cref="ArrangeParams.MinInflationFloor"/>。同时填 <see cref="ArrangeParams.BrimMax"/>、<see cref="ArrangeParams.PlateHasTreeSupport"/>。
    /// </summary>
    public static void UpdateSelectedItemsInflation(IList<ArrangePolygon> selected, ArrangeParams parameters)
    {
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.BrimMax = 0;
        parameters.PlateHasTreeSupport = false;
        foreach (ArrangePolygon ap in selected)
        {
            parameters.BrimMax = Math.Max(parameters.BrimMax, ap.BrimWidth);
            parameters.PlateHasTreeSupport |= ap.HasTreeSupport;
        }

        foreach (ArrangePolygon ap in selected)
        {
            ap.Inflation = parameters.MinObjDistance != 0 ? parameters.MinObjDistance / 2
                : Math.Max(parameters.PlateHasTreeSupport ? Scaled(parameters.BrimMax / 2) : Scaled(ap.BrimWidth), parameters.MinInflationFloor);
        }

        parameters.BrimSkirtDistance = Math.Max(parameters.BrimSkirtDistance, (float)parameters.BrimMax);
    }

    /// <summary>
    /// 固定件的外扩：实件同待排件；挤出标定区 0；盘上有树状支撑时擦料塔为最大边宽的一半；其余虚拟区 1 mm，逐件打印时为件距的一半加 1 mm，
    /// 并随盘的内缩平移。
    /// </summary>
    public static void UpdateUnselectedItemsInflation(IList<ArrangePolygon> unselected, ArrangeParams parameters)
    {
        ArgumentNullException.ThrowIfNull(unselected);
        ArgumentNullException.ThrowIfNull(parameters);
        long gap = Scaled(1.0);
        if (parameters.IsSeqPrint)
        {
            gap = Math.Max(gap, (parameters.MinObjDistance / 2) + Scaled(parameters.BedShrinkX + 1.0f));
            foreach (ArrangePolygon region in unselected)
            {
                if (region.IsVirtObject)
                {
                    region.TranslatePoly(Scaled(parameters.BedShrinkX + 1.0f), Scaled(parameters.BedShrinkY + 1.0f));
                }
            }
        }

        foreach (ArrangePolygon ap in unselected)
        {
            ap.Inflation = !ap.IsVirtObject ? (parameters.MinObjDistance == 0 ? Scaled(ap.BrimWidth) : parameters.MinObjDistance / 2)
                : ap.IsWipeTower && parameters.PlateHasTreeSupport ? Scaled(parameters.BrimMax / 2)
                : ap.IsExtrusionCaliObject ? 0 : gap;
        }
    }

    /// <summary>
    /// 排样用的床：各顶点向床包围盒中心移动。按层打印时内缩 bed_shrink 与最大边宽 / 裙边一半中的较大者，
    /// 使支撑首层不出盘；逐件打印时放大件距的一半，件的外扩可以伸出盘边。
    /// <paramref name="bedShape"/> 为未内缩的床（nm），空时抛异常。
    /// </summary>
    public static Point2[] GetShrinkBedPoints(IReadOnlyList<Point2> bedShape, ArrangeParams parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        long x = Scaled(parameters.BedShrinkX), y = Scaled(parameters.BedShrinkY);
        if (parameters.IsSeqPrint)
        {
            x -= parameters.MinObjDistance / 2;
            y -= parameters.MinObjDistance / 2;
        }
        else
        {
            long brim = Scaled(parameters.BrimSkirtDistance / 2);
            x = Math.Max(x, brim);
            y = Math.Max(y, brim);
        }

        return ShrinkBed(bedShape, x, y);
    }

    /// <summary>件自己必须落在其中的床：按层打印同 <see cref="GetShrinkBedPoints"/>；逐件打印时只内缩 bed_shrink，不放大。</summary>
    public static Point2[] GetPlacementBedPoints(IReadOnlyList<Point2> bedShape, ArrangeParams parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return parameters.IsSeqPrint
            ? ShrinkBed(bedShape, Scaled(parameters.BedShrinkX), Scaled(parameters.BedShrinkY))
            : GetShrinkBedPoints(bedShape, parameters);
    }

    private static Point2[] ShrinkBed(IReadOnlyList<Point2> bedShape, long x, long y)
    {
        ArgumentNullException.ThrowIfNull(bedShape);
        var pts = new Point2[bedShape.Count];
        for (int i = 0; i < pts.Length; i++)
        {
            pts[i] = bedShape[i];
        }

        (Point2 mn, Point2 mx) = PointsBoundingBox(pts);
        long cx = (mn.X + mx.X) / 2, cy = (mn.Y + mx.Y) / 2;
        for (int i = 0; i < pts.Length; i++)
        {
            pts[i] = new Point2(pts[i].X + (cx >= pts[i].X ? x : -x), pts[i].Y + (cy >= pts[i].Y ? y : -y));
        }

        return pts;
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
