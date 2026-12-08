using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 平面路径图案的调用口径（原版 FillParams 中本族用到的几项）：<see cref="Align"/> 为稀疏（原版 extrusion_role == erInternalInfill，按物体包围盒对齐、生成时先按块包围盒裁点）；
/// <see cref="ObjectHalf"/> 为物体包围盒半宽 / 半高（原版 PrintObject::bounding_box() = ±m_size/2，整数截断），只在对齐时用；
/// <see cref="Multiline"/> 为 <c>fill_multiline</c>（只稀疏 &gt; 1）；<see cref="AnchorNm"/>、<see cref="AnchorMaxNm"/> 为连接锚长与上限（顶 / 底面原版取 1000 mm）。
/// <see cref="Center"/> 为顶 / 底面的 <c>center_of_surface_pattern</c>；<see cref="BodyCentre"/> 为 each_model 时物体包围盒平移到的连通体中心（相对 P_I，没有时为 0）；
/// <see cref="FlowCalib"/> 为流量校准的顶面特殊顺序（原版 is_flow_calib）。
/// </summary>
internal readonly record struct PlanePathOptions(
    bool Align, Point2 ObjectHalf, int Multiline, long AnchorNm, long AnchorMaxNm, CenterOfSurfacePattern Center = CenterOfSurfacePattern.EachSurface, Point2 BodyCentre = default, bool FlowCalib = false)
{
    internal const long SolidAnchorNm = 1_000_000_000;

    /// <summary>圆角系数（只稀疏且图案可圆角时非 0）；<see cref="SmoothTolerance"/> 为缩放后的 <c>resolution</c>（原版 scaled&lt;double&gt;(params.resolution)）。</summary>
    internal double SmoothFactor { get; init; }

    internal double SmoothTolerance { get; init; }

    /// <summary>
    /// 填充顺序：只顶 / 底面的阿基米德弦、八角星螺线非 default（<see cref="InfillParameters.FillOrderOf"/>）。
    /// 非 default 时裁剪段按源路径次序（<see cref="RestoreSourcePathOrder"/>），inward 再整体逆序、逐段反向；流量校准的特殊顺序只在 default 时成立。
    /// </summary>
    internal SurfaceFillOrder FillOrder { get; init; }

    internal static PlanePathOptions Surface => new(false, default, 1, SolidAnchorNm, SolidAnchorNm);

    /// <summary>顶 / 底面：按 <paramref name="center"/> 取包围盒，不对齐、不多线，锚长 1000 mm。</summary>
    internal static PlanePathOptions TopBottom(CenterOfSurfacePattern center, Point2 objectHalf, Point2 bodyCentre) =>
        new(false, objectHalf, 1, SolidAnchorNm, SolidAnchorNm, center, bodyCentre);
}

/// <summary><c>center_of_surface_pattern</c> 的三种取值〔照 Lix PrintConfig〕。</summary>
internal enum CenterOfSurfacePattern
{
    /// <summary>each_surface（缺省）：每块各自的紧包围盒。</summary>
    EachSurface,

    /// <summary>each_model：物体包围盒（阿基米德弦 / 八角星螺线平移到所在连通体中心）转 −α。</summary>
    EachModel,

    EachAssembly,
}

/// <summary>
/// 平面路径族 <c>archimedeanchords</c>、<c>hilbertcurve</c>、<c>octagramspiral</c>，照原版直译
/// 〔照 Lix FillPlanePath.cpp：InfillPolylineClipper、_fill_surface_single、generate_*；FillPlanePath.hpp InfillPolylineOutput、centered()〕：
/// <list type="number">
/// <item>填充角不逐层交替；每个连通块（A ⊖ s/2，miter）绕实例锚点转 −α。</item>
/// <item>紧包围盒 = 旋转后外环包围盒四边外扩 100 nm，再外扩 round(s·n)。稀疏（对齐）取物体包围盒转 −α 后的四角包围盒；顶 / 底面按 <c>center_of_surface_pattern</c>：each_surface
/// 取紧包围盒，each_model 取物体包围盒（阿基米德弦 / 八角星螺线平移到所在连通体中心）转 −α 后的四角包围盒，each_assembly 取物体包围盒的扩展盒（不转）。
/// 平移量 = 阿基米德弦 / 八角星螺线取包围盒中心（整数截断），希尔伯特曲线取左下角；块与包围盒都平移到该点为原点。</item>
/// <item>间距 d = s·n ÷ 密度（float）；按图案生成点列（单位 d），每点 ×d 后 ⌊· + 0.5⌋ 取整；稀疏时同时按平移后的紧包围盒去掉连续三点同侧在外的中间点。</item>
/// <item>多线复制（只稀疏）；裁剪到块；密度 &gt; 50% 或锚长上限 &lt; 0.05 mm 时 chain_polylines 串接，否则按原版 connect_infill 沿边界连接；平移回去、转回任务坐标。</item>
/// </list>
/// 流量校准的顶面特殊顺序开启时，阿基米德弦顶面在串接一步改为中心螺线由内向外、最后打印（<see cref="FlowCalibOrder"/>）。
/// 圆角（<c>sparse_infill_smooth_factor</c>）照原版边生成边圆角（<see cref="CornerSmoother"/> 整条路径一个，单位 d，取整后与上一点相同的点不交出；只希尔伯特曲线与八角星螺线）；
/// 顶 / 底面填充顺序见 <see cref="PlanePathOptions.FillOrder"/>。
/// </summary>
internal static class PlanePathPattern
{
    private const long ScaledEpsilon = 100;

    internal static bool Is(InfillPattern pattern) =>
        pattern is InfillPattern.ArchimedeanChords or InfillPattern.HilbertCurve or InfillPattern.OctagramSpiral;

    private static bool Centered(InfillPattern pattern) => pattern != InfillPattern.HilbertCurve;

    internal static List<Point2[]> Generate(
        InfillGeometry geo, PolygonSet area, InfillPattern pattern, double baseDeg, long spacingNm, double densityPercent, long resolutionNm, Point2 anchor, PlanePathOptions o)
    {
        var result = new List<Point2[]>();
        float density = (float)(0.01 * densityPercent); // 原版 FillParams::density 为 float
        int multiline = Math.Max(1, o.Multiline);
        if (!Is(pattern) || !(density > 0) || spacingNm <= 0 || (pattern == InfillPattern.ArchimedeanChords && resolutionNm <= 0))
        {
            throw new InvalidOperationException("plane path infill needs a plane path pattern, a positive density, a positive spacing and (archimedean chords) a positive resolution (checked before generation)");
        }

        float angle = LixFillFrame.Angle(baseDeg, alternate: false, 0);
        PolygonSet shrunk = Shrunk(geo, area, spacingNm);
        double dist = (double)spacingNm * multiline / density;
        double rho = resolutionNm / dist;
        bool centered = Centered(pattern);
        bool dontConnect = o.AnchorMaxNm < 50_000; // 原版 FillParams::dont_connect()：anchor_length_max < 0.05 mm
        // 不按块的包围盒〔照 Lix FillPlanePath.cpp、Fill.cpp、FillBase.cpp〕：稀疏（对齐）与 each_model 取 this->bounding_box 转 −α（稀疏为物体包围盒；each_model 为物体包围盒，
        // 阿基米德弦 / 八角星螺线时平移到连通体中心），each_assembly 取 Fill::extended_object_bounding_box()（不转）。
        (long MinX, long MinY, long MaxX, long MaxY) objectBox = default;
        bool fixedBox = o.Align || o.Center != CenterOfSurfacePattern.EachSurface;
        if (o.Align || o.Center == CenterOfSurfacePattern.EachModel)
        {
            Point2 c = o.Align ? default : o.BodyCentre;
            objectBox = RotatedBox((c.X - o.ObjectHalf.X, c.Y - o.ObjectHalf.Y, c.X + o.ObjectHalf.X, c.Y + o.ObjectHalf.Y), -(double)angle);
        }
        else if (o.Center == CenterOfSurfacePattern.EachAssembly)
        {
            objectBox = ExtendedBox(o.ObjectHalf);
        }

        for (int q = 0; q < shrunk.Count; q++)
        {
            geo.Cancellation.ThrowIfCancellationRequested();
            List<Point2[]> rings = LixFillFrame.RotatedRings(shrunk[q], -(double)angle, anchor);
            (long sMinX, long sMinY, long sMaxX, long sMaxY) = LixFillFrame.Box(rings[0]);
            long grow = ScaledEpsilon + Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway((double)spacingNm * multiline);
            (sMinX, sMinY, sMaxX, sMaxY) = (sMinX - grow, sMinY - grow, sMaxX + grow, sMaxY + grow);
            (long bMinX, long bMinY, long bMaxX, long bMaxY) = fixedBox ? objectBox : (sMinX, sMinY, sMaxX, sMaxY);
            Point2 shift = centered ? new Point2((bMinX + bMaxX) / 2, (bMinY + bMaxY) / 2) : new Point2(bMinX, bMinY);
            for (int k = 0; k < rings.Count; k++)
            {
                Point2[] r = rings[k];
                for (int i = 0; i < r.Length; i++)
                {
                    r[i] = new Point2(r[i].X - shift.X, r[i].Y - shift.Y);
                }
            }

            long minX = (long)Math.Ceiling((bMinX - shift.X) / dist);
            long minY = (long)Math.Ceiling((bMinY - shift.Y) / dist);
            long maxX = (long)Math.Ceiling((bMaxX - shift.X) / dist);
            long maxY = (long)Math.Ceiling((bMaxY - shift.Y) / dist);
            var output = o.Align
                ? new PathOutput(dist, sMinX - shift.X, sMinY - shift.Y, sMaxX - shift.X, sMaxY - shift.Y)
                : new PathOutput(dist);

            // 原版 generate_path：系数（钳位后）非 0 的希尔伯特曲线 / 八角星螺线经 SmoothingPolylineOutput 生成；阿基米德弦不圆角（原版不覆写带参 generate）。
            double smooth = pattern == InfillPattern.ArchimedeanChords ? 0 : CornerSmoother.Sanitize(o.SmoothFactor);
            if (smooth != 0)
            {
                output.Smooth(new CornerSmoother(smooth, o.SmoothTolerance / dist));
            }
            switch (pattern)
            {
                case InfillPattern.ArchimedeanChords:
                    ArchimedeanChords(maxX, maxY, rho, output, geo);
                    break;
                case InfillPattern.HilbertCurve:
                    HilbertCurve(minX, minY, maxX, maxY, output, geo);
                    break;
                default:
                    OctagramSpiral(maxX, maxY, output, geo);
                    break;
            }

            output.Finish();
            List<Point2> polyline = output.Points;
            if (polyline.Count < 2)
            {
                continue;
            }

            List<Point2[]> polylines = MultilineFill.Apply([[.. polyline]], multiline, spacingNm, geo.Cancellation);
            List<Point2[]> pieces = geo.ClipLinesInside(polylines, geo.UnionRings(rings));
            if (pieces.Count == 0)
            {
                continue;
            }

            IEnumerable<Point2[]> chained = dontConnect || density > 0.5f
                ? o.FlowCalib && o.FillOrder == SurfaceFillOrder.Default && pattern == InfillPattern.ArchimedeanChords ? FlowCalibOrder(pieces)
                    : o.FillOrder != SurfaceFillOrder.Default ? SourceOrder(polyline, pieces, o.FillOrder == SurfaceFillOrder.Inward)
                    : ShortestPath.ChainPolylines(pieces)
                : BoundaryConnect.Connect(pieces, rings, spacingNm, Math.Min(o.AnchorNm, o.AnchorMaxNm), o.AnchorMaxNm, multiline);
            foreach (Point2[] pl in chained)
            {
                var moved = new Point2[pl.Length];
                for (int i = 0; i < pl.Length; i++)
                {
                    moved[i] = new Point2(pl[i].X + shift.X, pl[i].Y + shift.Y);
                }

                result.Add(LixFillFrame.RotateBack(moved, angle, anchor));
            }
        }

        return result;
    }

    /// <summary>
    /// 流量校准的顶面特殊顺序〔照 Lix FillPlanePath.cpp〕：裁剪后最长的一段（长度相同取在前的）为中心螺线，
    /// 首点离原点（平移后的块中心）的平方距离大于末点时反向，使其由内向外；其余各段照常 chain_polylines（不给起点），中心螺线接在最后。
    /// </summary>
    /// <summary>
    /// 填充顺序非 default 的串接〔照 OrcaSlicer FillPlanePath.cpp〕：裁剪段按源路径次序排（<see cref="RestoreSourcePathOrder"/>，
    /// 源路径由中心向外）；<paramref name="inward"/> 时整体逆序、逐段反向。
    /// </summary>
    private static List<Point2[]> SourceOrder(List<Point2> source, List<Point2[]> pieces, bool inward)
    {
        List<Point2[]> ordered = RestoreSourcePathOrder(source, pieces);
        if (inward)
        {
            ordered.Reverse();
            for (int i = 0; i < ordered.Count; i++)
            {
                Point2[] r = (Point2[])ordered[i].Clone();
                Array.Reverse(r);
                ordered[i] = r;
            }
        }

        return ordered;
    }

    /// <summary>
    /// 原版 restore_source_path_order〔照 OrcaSlicer ClipperUtils.cpp〕：源顶点按坐标记首次出现的下标；每段从首、尾各找第一个命中的源顶点定 front / back，
    /// 都不命中时按段首点到各源线段的平方距离找所在线段；front &gt; back 时反向并交换，front = back 且段走向与参照方向点积 &lt; 0 时反向；
    /// 排序键 = (front, (段首 − src[front])·(src[min(front + 1, n − 1)] − src[front]))。原版用不稳定的 std::sort，同键次序未定义，本实现取稳定排序。
    /// </summary>
    internal static List<Point2[]> RestoreSourcePathOrder(List<Point2> src, List<Point2[]> fragments)
    {
        if (src.Count < 2 || fragments.Count == 0)
        {
            return [.. fragments];
        }

        var index = new Dictionary<Point2, int>(src.Count);
        for (int i = 0; i < src.Count; i++)
        {
            index.TryAdd(src[i], i);
        }

        int n = src.Count;
        var frags = new Point2[fragments.Count][];
        var keys = new (int Front, double Offset)[fragments.Count];
        for (int k = 0; k < fragments.Count; k++)
        {
            Point2[] pl = fragments[k];
            int front = -1, back = -1;
            foreach (Point2 pt in pl)
            {
                if (index.TryGetValue(pt, out int f))
                {
                    front = f;
                    break;
                }
            }

            for (int i = pl.Length - 1; i >= 0; i--)
            {
                if (index.TryGetValue(pl[i], out int b))
                {
                    back = b;
                    break;
                }
            }

            double dirX, dirY;
            if (front < 0)
            {
                double best = double.MaxValue;
                for (int i = 0; i + 1 < n; i++)
                {
                    double d = SegmentDistanceSquared(pl[0], src[i], src[i + 1]);
                    if (d < best)
                    {
                        best = d;
                        front = i;
                    }
                }

                back = front;
                dirX = src[front + 1].X - (double)src[front].X;
                dirY = src[front + 1].Y - (double)src[front].Y;
            }
            else
            {
                Point2 hi = src[Math.Min(back + 1, n - 1)], lo = src[front > 0 ? front - 1 : 0];
                dirX = hi.X - (double)lo.X;
                dirY = hi.Y - (double)lo.Y;
            }

            if (front > back)
            {
                pl = (Point2[])pl.Clone();
                Array.Reverse(pl);
                (front, back) = (back, front);
            }
            else if (front == back && (((pl[^1].X - (double)pl[0].X) * dirX) + ((pl[^1].Y - (double)pl[0].Y) * dirY)) < 0)
            {
                pl = (Point2[])pl.Clone();
                Array.Reverse(pl);
            }

            Point2 s0 = src[front], s1 = src[Math.Min(front + 1, n - 1)];
            keys[k] = (front, ((pl[0].X - (double)s0.X) * (s1.X - (double)s0.X)) + ((pl[0].Y - (double)s0.Y) * (s1.Y - (double)s0.Y)));
            frags[k] = pl;
        }

        var order = new int[fragments.Count];
        for (int i = 0; i < order.Length; i++)
        {
            order[i] = i;
        }

        Collections.StableSort.Sort(order, Comparer<int>.Create((a, b) =>
        {
            int c = keys[a].Front.CompareTo(keys[b].Front);
            return c != 0 ? c : keys[a].Offset.CompareTo(keys[b].Offset);
        }));
        var sorted = new List<Point2[]>(order.Length);
        foreach (int i in order)
        {
            sorted.Add(frags[i]);
        }

        return sorted;
    }

    private static double SegmentDistanceSquared(Point2 p, Point2 a, Point2 b)
    {
        double vx = b.X - (double)a.X, vy = b.Y - (double)a.Y;
        double ax = p.X - (double)a.X, ay = p.Y - (double)a.Y;
        double l2 = (vx * vx) + (vy * vy);
        if (l2 == 0.0)
        {
            return (ax * ax) + (ay * ay);
        }

        double t = ((ax * vx) + (ay * vy)) / l2;
        if (t <= 0.0)
        {
            return (ax * ax) + (ay * ay);
        }

        if (t >= 1.0)
        {
            double bx = p.X - (double)b.X, by = p.Y - (double)b.Y;
            return (bx * bx) + (by * by);
        }

        double ex = (t * vx) - ax, ey = (t * vy) - ay;
        return (ex * ex) + (ey * ey);
    }

    private static List<Point2[]> FlowCalibOrder(List<Point2[]> pieces)
    {
        int longest = 0;
        double best = Length(pieces[0]);
        for (int i = 1; i < pieces.Count; i++)
        {
            double l = Length(pieces[i]);
            if (best < l)
            {
                best = l;
                longest = i;
            }
        }

        Point2[] spiral = pieces[longest];
        if (SquaredNorm(spiral[0]) > SquaredNorm(spiral[^1]))
        {
            spiral = [.. spiral];
            Array.Reverse(spiral);
        }

        var rest = new List<Point2[]>(pieces.Count - 1);
        for (int i = 0; i < pieces.Count; i++)
        {
            if (i != longest)
            {
                rest.Add(pieces[i]);
            }
        }

        List<Point2[]> chained = ShortestPath.ChainPolylines(rest);
        chained.Add(spiral);
        return chained;
    }

    private static long SquaredNorm(Point2 p) => (p.X * p.X) + (p.Y * p.Y);

    private static double Length(Point2[] l)
    {
        double sum = 0;
        for (int i = 1; i < l.Length; i++)
        {
            double dx = l[i].X - (double)l[i - 1].X, dy = l[i].Y - (double)l[i - 1].Y;
            sum += Math.Sqrt((dx * dx) + (dy * dy));
        }

        return sum;
    }

    /// <summary>
    /// 块 = A ⊖ s/2（miter，原版 Fill::fill_surface 的 offset_ex）。上游偶有近零面积、自接触的退化环（如 A→B→C→A→D），miter 内缩会在尖角处向外伸出斜接段，
    /// 得到比 A 还大的块；原版输入的轮廓不会退化、不出现此情形。内缩结果的包围盒越出 A 的包围盒时，与 A 求交去掉伸出部分（正常输入不触发，结果不变）。
    /// </summary>
    private static PolygonSet Shrunk(InfillGeometry geo, PolygonSet area, long spacingNm)
    {
        PolygonSet shrunk = geo.OffsetMiter(area, -(long)Numerics.Rounding.HalfUp(spacingNm, 2));
        if (shrunk.Count == 0)
        {
            return shrunk;
        }

        (long MinX, long MinY, long MaxX, long MaxY) a = (long.MaxValue, long.MaxValue, long.MinValue, long.MinValue);
        for (int q = 0; q < area.Count; q++)
        {
            (long x0, long y0, long x1, long y1) = LixFillFrame.Box(area[q].Outer);
            a = (Math.Min(a.MinX, x0), Math.Min(a.MinY, y0), Math.Max(a.MaxX, x1), Math.Max(a.MaxY, y1));
        }

        for (int q = 0; q < shrunk.Count; q++)
        {
            (long x0, long y0, long x1, long y1) = LixFillFrame.Box(shrunk[q].Outer);
            if (x0 < a.MinX || y0 < a.MinY || x1 > a.MaxX || y1 > a.MaxY)
            {
                return geo.Inter(shrunk, area);
            }
        }

        return shrunk;
    }

    /// <summary>物体包围盒 ±half 四角转 <paramref name="angle"/> 后的包围盒（原版 BoundingBox::rotated，Point::rotate 逐点四舍五入）。</summary>
    private static (long MinX, long MinY, long MaxX, long MaxY) RotatedBox((long MinX, long MinY, long MaxX, long MaxY) b, double angle)
    {
        Point2[] corners =
        [
            new(b.MinX, b.MinY), new(b.MaxX, b.MaxY), new(b.MinX, b.MaxY), new(b.MaxX, b.MinY),
        ];
        return LixFillFrame.Box(LixFillFrame.Rotate(corners, angle, default));
    }

    /// <summary>
    /// 原版 <c>Fill::extended_object_bounding_box()</c>〔照 Lix FillBase.cpp〕对物体包围盒 ±half：并入转置的两角得 ±m（m = max(半宽, 半高)），
    /// 再 <c>scaled(√2)</c>（逐分量乘后 coord_t 向零截断）。
    /// </summary>
    private static (long MinX, long MinY, long MaxX, long MaxY) ExtendedBox(Point2 half)
    {
        long m = Math.Max(half.X, half.Y);
        long lo = (long)(-m * Math.Sqrt(2.0));
        long hi = (long)(m * Math.Sqrt(2.0));
        return (lo, lo, hi, hi);
    }

    private static void ArchimedeanChords(long maxX, long maxY, double rho, PathOutput output, InfillGeometry geo)
    {
        double rmax = (Math.Sqrt(((double)maxX * maxX) + ((double)maxY * maxY)) * Math.Sqrt(2.0)) + 1.5;
        const double A = 1.0;
        double b = 1.0 / (2.0 * Math.PI);
        double theta = 0, r = 1;
        output.Add(0, 0);
        output.Add(1, 0);
        while (r < rmax)
        {
            double step = 2.0 * Math.Acos(1.0 - (rho / r));
            if (!(step > 0))
            {
                throw new InvalidOperationException("archimedean chords discretization step is not positive (resolution too large or zero)");
            }

            theta += step;
            r = A + (b * theta);
            output.Add(r * Math.Cos(theta), r * Math.Sin(theta));
            output.Check(geo);
        }
    }

    // 原版 hilbert_n_to_xy 的状态表，取自 Math::PlanePath HilbertCurve.pm。
    private static readonly int[] NextState = [4, 0, 0, 12, 0, 4, 4, 8, 12, 8, 8, 4, 8, 12, 12, 0];
    private static readonly int[] DigitToX = [0, 1, 1, 0, 0, 0, 1, 1, 1, 0, 0, 1, 1, 1, 0, 0];
    private static readonly int[] DigitToY = [0, 0, 1, 1, 0, 1, 1, 0, 1, 1, 0, 0, 1, 0, 0, 1];

    private static (long X, long Y) HilbertNToXy(ulong n)
    {
        int ndigits = 0;
        for (ulong nc = n; nc > 0; nc >>= 2)
        {
            ++ndigits;
        }

        int state = (ndigits & 1) != 0 ? 4 : 0;
        long x = 0, y = 0;
        for (int i = ndigits - 1; i >= 0; --i)
        {
            int digit = (int)((n >> (i * 2)) & 3);
            state += digit;
            x |= (long)DigitToX[state] << i;
            y |= (long)DigitToY[state] << i;
            state = NextState[state];
        }

        return (x, y);
    }

    private static void HilbertCurve(long minX, long minY, long maxX, long maxY, PathOutput output, InfillGeometry geo)
    {
        ulong sz = 2;
        ulong sz0 = (ulong)Math.Max(maxX + 1 - minX, maxY + 1 - minY);
        while (sz < sz0)
        {
            sz <<= 1;
        }

        ulong sz2 = checked(sz * sz);
        for (ulong i = 0; i < sz2; ++i)
        {
            (long x, long y) = HilbertNToXy(i);
            output.Add(x + minX, y + minY);
            output.Check(geo);
        }
    }

    private static void OctagramSpiral(long maxX, long maxY, PathOutput output, InfillGeometry geo)
    {
        double rmax = (Math.Sqrt(((double)maxX * maxX) + ((double)maxY * maxY)) * Math.Sqrt(2.0)) + 1.5;
        double r = 0;
        double rInc = Math.Sqrt(2.0);
        output.Add(0.0, 0.0);
        while (r < rmax)
        {
            r += rInc;
            double rx = r / Math.Sqrt(2.0);
            double r2 = r + rx;
            output.Add(r, 0.0);
            output.Add(r2, rx);
            output.Add(rx, rx);
            output.Add(rx, r2);
            output.Add(0.0, r);
            output.Add(-rx, r2);
            output.Add(-rx, rx);
            output.Add(-r2, rx);
            output.Add(-r, 0.0);
            output.Add(-r2, -rx);
            output.Add(-rx, -rx);
            output.Add(-rx, -r2);
            output.Add(0.0, -r);
            output.Add(rx, -r2);
            output.Add(rx, -rx);
            output.Add(r2 + rInc, -rx);
            output.Check(geo);
        }
    }

    /// <summary>
    /// 原版 InfillPolylineOutput / InfillPolylineClipper：点 ×d 后 ⌊· + 0.5⌋ 取整；带包围盒时，上一点与前后两点同在包围盒某一侧之外则删去上一点。
    /// </summary>
    private sealed class PathOutput
    {
        private const int Left = 1, Right = 2, Top = 4, Bottom = 8;
        private readonly double _scale;
        private readonly bool _clips;
        private readonly long _minX, _minY, _maxX, _maxY;
        private int _sidesPrev, _sidesThis, _calls;

        internal PathOutput(double scale) => _scale = scale;

        internal PathOutput(double scale, long minX, long minY, long maxX, long maxY)
        {
            _scale = scale;
            _clips = true;
            (_minX, _minY, _maxX, _maxY) = (minX, minY, maxX, maxY);
        }

        internal List<Point2> Points { get; } = [];

        // 原版 SmoothingPolylineOutput：点先经平滑器，交出的点取整后与上一个交出点相同则丢弃。
        private CornerSmoother? _smoother;
        private Action<Vec2d>? _emit;
        private Point2 _lastSnapped;
        private bool _hasLastSnapped;

        internal void Smooth(CornerSmoother smoother)
        {
            _smoother = smoother;
            _emit = pt =>
            {
                Point2 snapped = Scaled(pt.X, pt.Y);
                if (_hasLastSnapped && snapped == _lastSnapped)
                {
                    return;
                }

                _lastSnapped = snapped;
                _hasLastSnapped = true;
                AddPoint(pt.X, pt.Y);
            };
        }

        internal void Finish()
        {
            if (_smoother is not null)
            {
                _smoother.Flush(_emit!);
            }
        }

        private Point2 Scaled(double x, double y) => new((long)Math.Floor((x * _scale) + 0.5), (long)Math.Floor((y * _scale) + 0.5));

        internal void Add(double x, double y)
        {
            if (_smoother is not null)
            {
                _smoother.Push(new Vec2d(x, y), _emit!);
                return;
            }

            AddPoint(x, y);
        }

        private void AddPoint(double x, double y)
        {
            Point2 pt = Scaled(x, y);
            if (!_clips)
            {
                Points.Add(pt);
                return;
            }

            if (Points.Count < 2)
            {
                if (Points.Count == 0)
                {
                    _sidesPrev = Sides(pt);
                }
                else
                {
                    _sidesThis = Sides(pt);
                }

                Points.Add(pt);
                return;
            }

            int sidesNext = Sides(pt);
            if (_sidesThis == 0 || (_sidesPrev & _sidesThis & sidesNext) == 0)
            {
                _sidesPrev = _sidesThis;
            }
            else
            {
                Points.RemoveAt(Points.Count - 1);
            }

            Points.Add(pt);
            _sidesThis = sidesNext;
        }

        internal void Check(InfillGeometry geo)
        {
            if ((++_calls & 0x3FFF) == 0)
            {
                geo.Cancellation.ThrowIfCancellationRequested();
            }
        }

        private int Sides(Point2 p) =>
            (p.X < _minX ? Left : 0) + (p.X > _maxX ? Right : 0) + (p.Y < _minY ? Bottom : 0) + (p.Y > _maxY ? Top : 0);
    }
}
