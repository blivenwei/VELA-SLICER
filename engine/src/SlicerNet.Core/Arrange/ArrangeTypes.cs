using System;
using System.Collections.Generic;
using SlicerNet.Core.Arrange.Nest;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Arrange;

/// <summary>
/// 一个待排（或固定）的平面轮廓（Lix <c>arrangement::ArrangePolygon</c>）。坐标为 nm（SCALING_FACTOR = 1e-6）。排样只读外轮廓 <see cref="Contour"/>（孔被忽略）；
/// 旋转为弧度，绕原点，先转后移。<see cref="Arrangement.Arrange(IList{ArrangePolygon}, IReadOnlyList{ArrangePolygon}, ArrangeBed, ArrangeParams)"/> 返回时改写待排件的
/// <see cref="Translation"/>、<see cref="Rotation"/>、<see cref="BedIdx"/> 与 <see cref="ItemId"/>（排放顺序）。
/// </summary>
public sealed class ArrangePolygon
{
    /// <summary>外轮廓（未变换）。点数 &lt; 3 的件不参与排样，结果字段保持不变。</summary>
    public Point2[] Contour { get; set; } = [];

    /// <summary>孔（未变换）。排样不使用，只随 <see cref="TransformedContour"/> 等一并变换，供调用方往返。</summary>
    public Point2[][] Holes { get; set; } = [];

    /// <summary>平移（nm）。</summary>
    public Point2 Translation { get; set; }

    /// <summary>旋转（弧度）。</summary>
    public double Rotation { get; set; }

    /// <summary>外扩（nm）。返回时为件实际按之算间距的外扩：离盘边近的件会减小。</summary>
    public long Inflation { get; set; }

    /// <summary>
    /// 所在盘号；输入时也是固定件所在盘。<see cref="Arrangement.Unarranged"/>（-1）照原版即"放不下"：
    /// 待排件若以 -1 输入，选择阶段会跳过它，因此调用方应先置 0。
    /// </summary>
    public int BedIdx { get; set; } = Arrangement.Unarranged;

    /// <summary>优先级：大者先排。</summary>
    public int Priority { get; set; }

    /// <summary>锁定的盘（胶水层使用；排样本身不读）。</summary>
    public int LockedPlate { get; set; } = -1;

    /// <summary>虚拟件（排除区、擦料塔等）：不计入对齐、得分里的已放件与多色判断。</summary>
    public bool IsVirtObject { get; set; }

    public bool IsExtrusionCaliObject { get; set; }

    /// <summary>擦料塔：盘上有树状支撑的件时外扩取最大边宽的一半。</summary>
    public bool IsWipeTower { get; set; }

    public bool HasTreeSupport { get; set; }

    public int Row { get; set; }

    public int Col { get; set; }

    /// <summary>件用到的挤出机号（多色判断与换料次数）。</summary>
    public int[] ExtrudeIds { get; set; } = [];

    /// <summary>这些耗材的材料种类（filament_type，如 PLA）；空：未知，按耗材号判断。</summary>
    public string[] Materials { get; set; } = [];

    /// <summary>用来比较的材料种类，已排序去重；种类没有写出时各耗材各算一种。</summary>
    internal string[] MaterialSet()
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < ExtrudeIds.Length; i++)
        {
            set.Add(i < Materials.Length && Materials[i].Length > 0 ? Materials[i] : "#" + ExtrudeIds[i].ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return [.. set];
    }

    /// <summary>耗材温度类型：0 高温、1 低温、2 高低温兼容、3 未定义、-1 未设。</summary>
    public int FilamentTempType { get; set; } = -1;

    public int BedTemp { get; set; }

    public int PrintTemp { get; set; }

    /// <summary>首层热床温度：排样按它分组。</summary>
    public int FirstBedTemp { get; set; }

    public int FirstPrintTemp { get; set; }

    public int VitrifyTemp { get; set; }

    /// <summary>输入时为件号；返回时为排放顺序号（只对放下的件更新）。</summary>
    public int ItemId { get; set; }

    public int IsApplied { get; set; }

    /// <summary>件高（mm）。</summary>
    public double Height { get; set; }

    /// <summary>裙边宽（mm）。</summary>
    public double BrimWidth { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary><c>is_arranged()</c>。</summary>
    public bool IsArranged => BedIdx != Arrangement.Unarranged;

    /// <summary>浅复制（数组共享）。</summary>
    public ArrangePolygon Clone() => (ArrangePolygon)MemberwiseClone();

    public Point2[] TransformedContour()
    {
        NShape s = NestGeo.Translate(NestGeo.Rotate(new NShape(Contour), Rotation), Translation);
        return s.Contour;
    }

    /// <summary>就地平移轮廓与孔（<c>poly.translate</c>）。</summary>
    public void TranslatePoly(long dx, long dy)
    {
        var d = new Point2(dx, dy);
        Contour = NestGeo.TranslateRing(Contour, d);
        var holes = new Point2[Holes.Length][];
        for (int h = 0; h < holes.Length; h++)
        {
            holes[h] = NestGeo.TranslateRing(Holes[h], d);
        }

        Holes = holes;
    }
}

/// <summary>排样参数（Lix <c>arrangement::ArrangeParams</c>）。长度单位：标 nm 的为 nm，其余为 mm。</summary>
public sealed class ArrangeParams
{
    public long MinObjDistance { get; set; }

    /// <summary>优化精度 0–1（每条 NFP 的起点数与每次局部优化的迭代上限随之增减）。</summary>
    public float Accuracy { get; set; } = 1f;

    /// <summary>并行：各起点的局部优化与逐件 NFP；结果按下标收集，与串行相同。</summary>
    public bool Parallel { get; set; } = true;

    public bool AllowRotations { get; set; }

    /// <summary>每盘排完后把整堆对中（或对到 <see cref="AlignCenter"/>）。</summary>
    public bool DoFinalAlign { get; set; } = true;

    public bool AllowMultiMaterialsOnSamePlate { get; set; } = true;

    public bool AvoidExtrusionCaliRegion { get; set; } = true;

    /// <summary>逐件打印。</summary>
    public bool IsSeqPrint { get; set; }

    public bool AlignToYAxis { get; set; }

    /// <summary>盘每边内缩（mm）。</summary>
    public float BedShrinkX { get; set; }

    public float BedShrinkY { get; set; }

    public float BrimSkirtDistance { get; set; }

    /// <summary>切片的逐件避让检查对每件逐件裙边另加的外扩（mm），没有逐件裙边时为 0；由调用方按配置填。</summary>
    public float ObjectSkirtOffset { get; set; }

    /// <summary>待排件里最大的边宽（mm），由 <see cref="Arrangement.UpdateSelectedItemsInflation"/> 填。</summary>
    public double BrimMax { get; set; }

    /// <summary>待排件里有带树状支撑的，由 <see cref="Arrangement.UpdateSelectedItemsInflation"/> 填。</summary>
    public bool PlateHasTreeSupport { get; set; }

    /// <summary>没有指定件距时外扩的下限（nm），0 = 不用。</summary>
    public long MinInflationFloor { get; set; }

    public float ClearanceHeightToRod { get; set; }

    public float ClearanceHeightToLid { get; set; }

    public float ClearanceRadius { get; set; }

    public float NozzleHeight { get; set; }

    public float PrintableHeight { get; set; } = 256.0f;

    public (double X, double Y) AlignCenter { get; set; } = (0.5, 0.5);

    public Action<int, string>? ProgressInd { get; set; }

    public Action<ArrangePolygon>? OnPacked { get; set; }

    /// <summary>返回真则取消。</summary>
    public Func<bool>? StopCondition { get; set; }

    /// <summary>浅复制。</summary>
    public ArrangeParams Clone() => (ArrangeParams)MemberwiseClone();
}

/// <summary>床的种类。</summary>
public enum ArrangeBedKind
{
    /// <summary>矩形（<c>BoundingBox</c>）。</summary>
    Box,

    /// <summary>圆（<c>CircleBed</c>）。</summary>
    Circle,

    /// <summary>任意多边形（<c>Polygon</c>）。</summary>
    Polygon,

    /// <summary>无限大（<c>InfiniteBed</c>）。</summary>
    Infinite,
}

/// <summary>排样的床（Lix 的 BoundingBox / CircleBed / Polygon / InfiniteBed 四种之一）。坐标 nm。</summary>
public sealed class ArrangeBed
{
    private ArrangeBed(ArrangeBedKind kind, Point2 min, Point2 max, Point2 center, double radius, Point2[] points)
    {
        Kind = kind;
        Min = min;
        Max = max;
        Center = center;
        Radius = radius;
        Points = points;
    }

    public ArrangeBedKind Kind { get; }

    /// <summary>矩形床的最小角。</summary>
    public Point2 Min { get; }

    /// <summary>矩形床的最大角。</summary>
    public Point2 Max { get; }

    /// <summary>圆床或无限床的中心。</summary>
    public Point2 Center { get; }

    /// <summary>圆床半径（nm）。</summary>
    public double Radius { get; }

    /// <summary>多边形床的顶点（逆时针，同 get_bed_shape）。</summary>
    public Point2[] Points { get; }

    public static ArrangeBed Box(Point2 min, Point2 max) => new(ArrangeBedKind.Box, min, max, default, 0, []);

    public static ArrangeBed Circle(Point2 center, double radius) => new(ArrangeBedKind.Circle, default, default, center, radius, []);

    public static ArrangeBed Polygon(Point2[] points) => new(ArrangeBedKind.Polygon, default, default, default, 0, points);

    public static ArrangeBed Infinite(Point2 center = default) => new(ArrangeBedKind.Infinite, default, default, center, 0, []);

    /// <summary>
    /// 由床的顶点判定种类（<c>call_with_bed</c>）：空 → 无限（中心原点）；1 点 → 以该点为中心的无限床；
    /// 多边形面积与包围盒面积之比差不到 1e-3 → 矩形；各顶点到包围盒中心的距离都在平均值 ±1000 nm 内 → 圆；否则多边形。
    /// </summary>
    public static ArrangeBed FromPoints(IReadOnlyList<Point2> bed)
    {
        if (bed.Count == 0)
        {
            return Infinite();
        }

        if (bed.Count == 1)
        {
            return Infinite(bed[0]);
        }

        (Point2 bbMin, Point2 bbMax) = Arrangement.PointsBoundingBox(bed);
        var center = new Point2((bbMin.X + bbMax.X) / 2, (bbMin.Y + bbMax.Y) / 2);

        // to_circle
        double avgDist = 0;
        var dists = new double[bed.Count];
        for (int i = 0; i < bed.Count; i++)
        {
            double dx = (double)bed[i].X - center.X;
            double dy = (double)bed[i].Y - center.Y;
            dists[i] = Math.Sqrt(dx * dx + dy * dy);
            avgDist += dists[i];
        }

        avgDist /= dists.Length;
        double radius = avgDist;
        foreach (double el in dists)
        {
            if (Math.Abs(el - avgDist) > 10 * (Arrangement.Epsilon / Arrangement.ScalingFactor))
            {
                radius = double.NaN;
                break;
            }
        }

        double parea = Math.Abs(Arrangement.PolygonArea(bed));
        double bbArea = (double)(bbMax.X - bbMin.X) * (bbMax.Y - bbMin.Y);
        if ((1.0 - parea / bbArea) < 1e-3)
        {
            return Box(bbMin, bbMax);
        }

        if (!double.IsNaN(radius))
        {
            return Circle(center, radius);
        }

        var pts = new Point2[bed.Count];
        for (int i = 0; i < pts.Length; i++)
        {
            pts[i] = bed[i];
        }

        return Polygon(pts);
    }

    internal NestBin ToNestBin() => Kind switch
    {
        ArrangeBedKind.Box => NestBin.OfBox(NBox.Of(Min, Max)),
        ArrangeBedKind.Circle => NestBin.OfCircle(new NCircle(Center, Radius)),
        ArrangeBedKind.Polygon => NestBin.OfPolygon(new NShape(Points)),
        _ => NestBin.OfBox(NBox.Infinite(Center)),
    };
}
