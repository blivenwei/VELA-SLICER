using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 自动 brim 宽度：按零件组的第 0 层截面求每个岛的 brim 宽度。纯函数，与调度无关。
/// 数值：几何量由整数坐标换算为 mm 后按 binary64 计算（与参照实现同为浮点判据）。
/// </summary>
public static class AutoBrimWidth
{
    /// <summary>零件接触判定的外扩量：0.05 mm。</summary>
    public const long ContactOffsetNm = 50_000;

    private const double Nm = 1e-6;

    /// <summary>
    /// 材料附着系数 a 与参考热长度 L_ref。数据按参照实现（Lix <c>MaterialType</c>）的材料类型表建表，按 <c>filament_type</c> 名称逐字匹配，只取这两列；表外取 a = 1、L_ref = 200。
    /// </summary>
    private static readonly Dictionary<string, (double A, double LRef)> Materials = new(StringComparer.Ordinal)
    {
        ["ABS"] = (1, 100),
        ["ABS-CF"] = (1, 100),
        ["ABS-GF"] = (1, 100),
        ["ASA"] = (1, 100),
        ["ASA-CF"] = (1, 100),
        ["ASA-GF"] = (1, 100),
        ["ASA-AERO"] = (1, 100),
        ["BVOH"] = (1, 200),
        ["CoPE"] = (1, 200),
        ["EVA"] = (1, 200),
        ["FLEX"] = (0.5, 1000),
        ["HIPS"] = (1, 200),
        ["PA"] = (1, 100),
        ["PA-CF"] = (1, 100),
        ["PA-GF"] = (1, 100),
        ["PA6"] = (1, 100),
        ["PA6-CF"] = (1, 100),
        ["PA6-GF"] = (1, 100),
        ["PA11"] = (1, 100),
        ["PA11-CF"] = (1, 100),
        ["PA11-GF"] = (1, 100),
        ["PA12"] = (1, 100),
        ["PA12-CF"] = (1, 100),
        ["PA12-GF"] = (1, 100),
        ["PAHT"] = (1, 200),
        ["PAHT-CF"] = (1, 200),
        ["PAHT-GF"] = (1, 200),
        ["PC"] = (1, 40),
        ["PC-ABS"] = (1, 80),
        ["PC-CF"] = (1, 80),
        ["PC-PBT"] = (1, 40),
        ["PCL"] = (1, 200),
        ["PCTG"] = (2, 200),
        ["PE"] = (1, 200),
        ["PE-CF"] = (1, 200),
        ["PE-GF"] = (1, 200),
        ["PEI-1010"] = (1, 200),
        ["PEI-1010-CF"] = (1, 200),
        ["PEI-1010-GF"] = (1, 200),
        ["PEI-9085"] = (1, 200),
        ["PEI-9085-CF"] = (1, 200),
        ["PEI-9085-GF"] = (1, 200),
        ["PEEK"] = (1, 200),
        ["PEEK-CF"] = (1, 200),
        ["PEEK-GF"] = (1, 200),
        ["PEKK"] = (1, 200),
        ["PEKK-CF"] = (1, 200),
        ["PES"] = (1, 200),
        ["PET"] = (2, 100),
        ["PET-CF"] = (2, 100),
        ["PET-GF"] = (2, 100),
        ["PETG"] = (2, 100),
        ["PETG-CF"] = (1, 100),
        ["PETG-GF"] = (1, 100),
        ["PHA"] = (1, 200),
        ["PI"] = (1, 200),
        ["PLA"] = (1, 200),
        ["PLA-AERO"] = (1, 200),
        ["PLA-CF"] = (1, 200),
        ["POM"] = (1, 200),
        ["PP"] = (1, 200),
        ["PP-CF"] = (1, 200),
        ["PP-GF"] = (1, 200),
        ["PPA-CF"] = (1, 200),
        ["PPA-GF"] = (1, 200),
        ["PPS"] = (1, 200),
        ["PPS-CF"] = (1, 200),
        ["PPSU"] = (1, 200),
        ["PSU"] = (1, 200),
        ["PVA"] = (1, 200),
        ["PVB"] = (1, 200),
        ["PVDF"] = (1, 200),
        ["SBS"] = (1, 200),
        ["TPI"] = (1, 200),
        ["TPU"] = (0.5, 1000),
    };

    /// <summary>（a, L_ref）；表外 (1, 200)。</summary>
    public static (double A, double LRef) Material(string filamentType)
    {
        ArgumentNullException.ThrowIfNull(filamentType);
        return Materials.TryGetValue(filamentType, out var m) ? m : (1, 200);
    }

    /// <summary>一个零件组的输入。</summary>
    /// <param name="Section">组截面 E（组内零件第 0 层截面之并，象脚补偿之前），规范形式。</param>
    /// <param name="HeightNm">组高 H（nm）。</param>
    public readonly record struct GroupInput(PolygonSet Section, long HeightNm, double A, double LRef);

    public readonly record struct IslandWidth(int Island, long WidthNm);

    /// <summary>
    /// 组的宽度 W 与逐岛修正后的宽度。<paramref name="speedMmS"/> 为速度项 v（mm/s；调用方求出，≤ 0 时已换成 250）；<paramref name="lineSpacingNm"/> 为线距 p。
    /// <paramref name="islandPieces"/> 非 null 时逐岛修正按这些块求（组截面与补偿后轮廓之交），组宽仍按组截面。
    /// </summary>
    public static (long GroupWidthNm, IReadOnlyList<IslandWidth> Islands) Compute(in GroupInput group, double speedMmS, long lineSpacingNm, PolygonSet? islandPieces = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lineSpacingNm);

        PolygonSet e = group.Section;
        var islands = new List<IslandWidth>();
        if (e.Count == 0)
        {
            return (0, islands);
        }

        double p = lineSpacingNm * Nm;
        double h = group.HeightNm * Nm;
        (double bx, double by) = Extent(e);
        double l = Math.Sqrt((bx * bx) + (by * by));
        (double ix, double iy) = CentroidalMoments(e);
        double eta = Math.Max(ix > 0 ? h * by / ix : double.PositiveInfinity, iy > 0 ? h * bx / iy : double.PositiveInfinity) * h / 1920;
        double thermal = l * 8 / group.LRef * Math.Min(h, 30) / 30;
        double w0 = group.A * Math.Min(Math.Min(Math.Max(eta * speedMmS, thermal), 18), 1.5 * l);
        if (w0 < 5 && w0 < 1.5 * l)
        {
            w0 = 0;
        }

        if (w0 > 18)
        {
            w0 = 18;
        }

        // 量化照原版数值类型（Lix Brim.cpp）：组宽先按 binary64 量化再缩放存 float；逐岛修正与再量化都在缩放后的 float 里做（scaled_flow_width 为 float(线距 nm)）。
        // 若在 mm 下用 binary64 再量化，恰为线距整数倍的宽度会因末位舍入少两圈（例：5.356188 mm 落成 4.463490 mm）。
        double w = Quantize(w0, p);
        float wScaled = (float)(w / Nm);
        float flowScaled = lineSpacingNm;
        float additionalScaled = (float)(Quantize(5, p) / Nm);
        PolygonSet pieces = islandPieces ?? e;
        for (int k = 0; k < pieces.Count; k++)
        {
            Polygon island = pieces[k];
            float wi = wScaled;
            if (wScaled < 5 / Nm && h > 10)
            {
                double perimeter = Perimeter(island.Outer);
                if (perimeter > 0 && Math.Abs(SignedArea(island)) / perimeter < 1.1 && wScaled < flowScaled)
                {
                    wi = wScaled + additionalScaled;
                }
            }

            (long ex, long ey) = ExtentNm(island.Outer);
            wi = Math.Min(wi, (float)Math.Max(ex, ey));
            wi = MathF.Floor(wi / flowScaled / 2) * flowScaled * 2;
            islands.Add(new IslandWidth(k, (long)wi)); // 原版以该 float 作偏置量；量化后为整数 nm，截断不改值
        }

        return ((long)wScaled, islands);
    }

    /// <summary>把各零件第 0 层截面按"外扩 0.05 mm 后有交集"取传递闭包分组，返回每组的零件下标（升序，组按最小下标排序）。</summary>
    public static List<List<int>> Group(IReadOnlyList<PolygonSet> partSections)
    {
        ArgumentNullException.ThrowIfNull(partSections);
        int n = partSections.Count;
        var grown = new PolygonSet[n];
        var opts = new OffsetOptions { Join = JoinKind.Miter, Region = new RegionOptions { SimplifyTolerance = 0 } };
        for (int i = 0; i < n; i++)
        {
            grown[i] = partSections[i].Count == 0 ? PolygonSet.Empty : RegionOps.Offset(RingInput.FromSet(partSections[i]), ContactOffsetNm, opts);
        }

        var parent = new int[n];
        for (int i = 0; i < n; i++)
        {
            parent[i] = i;
        }

        int Find(int x)
        {
            while (parent[x] != x)
            {
                x = parent[x] = parent[parent[x]];
            }

            return x;
        }

        for (int i = 0; i < n; i++)
        {
            for (int j = i + 1; j < n; j++)
            {
                if (grown[i].Count == 0 || grown[j].Count == 0 || Find(i) == Find(j))
                {
                    continue;
                }

                PolygonSet x = RegionOps.Intersection(RingInput.FromSet(grown[i]), FillRule.NonZero, RingInput.FromSet(grown[j]), FillRule.NonZero, default);
                if (x.Count > 0)
                {
                    parent[Math.Max(Find(i), Find(j))] = Math.Min(Find(i), Find(j));
                }
            }
        }

        var groups = new SortedDictionary<int, List<int>>();
        for (int i = 0; i < n; i++)
        {
            int r = Find(i);
            if (!groups.TryGetValue(r, out List<int>? g))
            {
                groups[r] = g = [];
            }

            g.Add(i);
        }

        return [.. groups.Values];
    }

    /// <summary>W = ⌊W₀ / (2p)⌋ · 2p，mm。</summary>
    private static double Quantize(double w0, double p) => Math.Floor(w0 / (2 * p)) * 2 * p;

    private static (double X, double Y) Extent(PolygonSet e)
    {
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        for (int k = 0; k < e.Count; k++)
        {
            foreach (Point2 q in e[k].Outer)
            {
                minX = Math.Min(minX, q.X);
                minY = Math.Min(minY, q.Y);
                maxX = Math.Max(maxX, q.X);
                maxY = Math.Max(maxY, q.Y);
            }
        }

        return ((maxX - minX) * Nm, (maxY - minY) * Nm);
    }

    /// <summary>环的包围盒边长（nm），同原版 <c>contour.bounding_box().size()</c>。</summary>
    private static (long X, long Y) ExtentNm(ReadOnlySpan<Point2> ring)
    {
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2 q in ring)
        {
            minX = Math.Min(minX, q.X);
            minY = Math.Min(minY, q.Y);
            maxX = Math.Max(maxX, q.X);
            maxY = Math.Max(maxY, q.Y);
        }

        return (maxX - minX, maxY - minY);
    }

    private static double Perimeter(ReadOnlySpan<Point2> ring)
    {
        double s = 0;
        for (int i = 0; i < ring.Length; i++)
        {
            Point2 a = ring[i], b = ring[(i + 1) % ring.Length];
            s += Math.Sqrt(Sq((b.X - a.X) * Nm) + Sq((b.Y - a.Y) * Nm));
        }

        return s;
    }

    private static double Sq(double v) => v * v;

    /// <summary>岛的有向面积（mm²；外环逆时针为正、孔顺时针为负，规范形式下之和即净面积）。</summary>
    private static double SignedArea(Polygon island)
    {
        double s = RingArea(island.Outer, 0, 0);
        for (int hIdx = 0; hIdx < island.HoleCount; hIdx++)
        {
            s += RingArea(island.Hole(hIdx), 0, 0);
        }

        return s;
    }

    private static double RingArea(ReadOnlySpan<Point2> ring, long ox, long oy)
    {
        double s = 0;
        for (int i = 0; i < ring.Length; i++)
        {
            Point2 a = ring[i], b = ring[(i + 1) % ring.Length];
            double ax = (a.X - ox) * Nm, ay = (a.Y - oy) * Nm, bx = (b.X - ox) * Nm, by = (b.Y - oy) * Nm;
            s += (ax * by) - (bx * ay);
        }

        return s / 2;
    }

    /// <summary>
    /// E 对其整体形心的面积二阶矩（mm⁴）：I_x = ∫(y − ȳ)² dA，I_y = ∫(x − x̄)² dA（多个岛按平行轴定理合成、孔扣除，
    /// 这里对全部环的有向积分直接求和，结果相同）。坐标先平移到包围盒最小角，减小舍入。
    /// </summary>
    private static (double Ix, double Iy) CentroidalMoments(PolygonSet e)
    {
        long ox = long.MaxValue, oy = long.MaxValue;
        for (int k = 0; k < e.Count; k++)
        {
            foreach (Point2 q in e[k].Outer)
            {
                ox = Math.Min(ox, q.X);
                oy = Math.Min(oy, q.Y);
            }
        }

        double area = 0, sx = 0, sy = 0, sxx = 0, syy = 0;
        void Ring(ReadOnlySpan<Point2> ring)
        {
            for (int i = 0; i < ring.Length; i++)
            {
                Point2 a = ring[i], b = ring[(i + 1) % ring.Length];
                double ax = (a.X - ox) * Nm, ay = (a.Y - oy) * Nm, bx = (b.X - ox) * Nm, by = (b.Y - oy) * Nm;
                double c = (ax * by) - (bx * ay);
                area += c / 2;
                sx += (ax + bx) * c / 6;
                sy += (ay + by) * c / 6;
                sxx += ((ax * ax) + (ax * bx) + (bx * bx)) * c / 12;
                syy += ((ay * ay) + (ay * by) + (by * by)) * c / 12;
            }
        }

        for (int k = 0; k < e.Count; k++)
        {
            Ring(e[k].Outer);
            for (int hIdx = 0; hIdx < e[k].HoleCount; hIdx++)
            {
                Ring(e[k].Hole(hIdx));
            }
        }

        if (area <= 0)
        {
            return (0, 0);
        }

        double cx = sx / area, cy = sy / area;
        return (syy - (area * cy * cy), sxx - (area * cx * cx));
    }
}
