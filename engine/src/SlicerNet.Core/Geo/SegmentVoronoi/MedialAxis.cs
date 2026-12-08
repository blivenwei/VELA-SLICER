using System;
using System.Collections.Generic;
using System.Threading;

namespace SlicerNet.Core.Geo.SegmentVoronoi;

/// <summary>
/// 带宽折线（参照实现 ThickPolyline）：点列与逐段两端线宽。<see cref="Widths"/> 长度为 2·(点数 − 1)，第 i 段（点 i → i+1）的起点宽为 Widths[2i]、终点宽为 Widths[2i+1]（nm）。
/// <see cref="StartIsEndpoint"/> / <see cref="EndIsEndpoint"/> 表示该端是骨架的自由端（不与其他折线相接）。
/// </summary>
internal sealed record ThickPolyline(Point2[] Points, double[] Widths, bool StartIsEndpoint, bool EndIsEndpoint);

/// <summary>中轴线（参照实现 <c>ExPolygon::medial_axis(min_width, max_width, ThickPolylines*)</c>：<c>Geometry::MedialAxis::build</c>
/// 加外层的端点延伸到边界、删短折线与重连）。输入一个多边形（外环 + 孔），返回带宽折线。</summary>
internal static class MedialAxis
{
    /// <param name="polygon">一个多边形（外环逆时针、孔顺时针，规范形式）。</param>
    /// <param name="minWidthNm">最小宽度（nm）：更窄处不出骨架。</param>
    /// <param name="maxWidthNm">最大宽度（nm）：更宽处不出骨架；端点延伸量。</param>
    /// <param name="frameOrigin">原版物体坐标系原点（线段 Voronoi 在该坐标系里构造与检出）；缺省 0。</param>
    public static List<ThickPolyline> Compute(Polygon polygon, double minWidthNm, double maxWidthNm, CancellationToken ct, Point2 frameOrigin = default)
    {
        ArgumentNullException.ThrowIfNull(polygon);

        // 〔Lix ExPolygon.cpp lines()〕外环各边（含末点 → 首点的闭合边）在前，各孔依次在后。
        List<(Point2 A, Point2 B)> segments = BoundarySegments(polygon);
        // 〔Lix MedialAxis.cpp〕boost 构造加原版的检出与旋转修复：种子边次序与走向决定折线走向。
        SegmentVoronoiDiagram vd = SegmentVoronoiDiagram.BuildRepaired(segments, frameOrigin, ct);
        if (!vd.IsValid)
        {
            // 〔Lix 3bd21e04 MedialAxis.cpp〕旋转也修不好时，对多边形做 2·SCALED_EPSILON 的形态学闭运算（closing_ex = offset2_ex(+δ, −δ)，斜接、限 3）滤掉极细的线与孔，
            // 以闭运算结果的全部边重算；仍无效时照原版沿用该图（原版只记错误日志）。延伸与删短仍按原多边形（原版 m_expolygon 不变）。
            PolygonSet closed = Support.ClassicGeo.Offset2Ex(PolygonSet.Create([polygon]), (float)(2.0 * MedialAxisGeometry.ScaledEpsilon), -(float)(2.0 * MedialAxisGeometry.ScaledEpsilon));
            segments = [];
            for (int i = 0; i < closed.Count; i++)
            {
                segments.AddRange(BoundarySegments(closed[i]));
            }

            vd = SegmentVoronoiDiagram.BuildRepaired(segments, frameOrigin, ct);
        }

        List<ThickChain> chains = MedialAxisSkeleton.Extract(vd, segments, minWidthNm, maxWidthNm, ct);
        ct.ThrowIfCancellationRequested();

        bool removed = ExtendAndPrune(polygon, chains, maxWidthNm);
        if (removed)
        {
            Reconnect(chains);
        }

        var result = new List<ThickPolyline>(chains.Count);
        foreach (ThickChain c in chains)
        {
            result.Add(c.ToRecord());
        }

        return result;
    }

    private static List<(Point2 A, Point2 B)> BoundarySegments(Polygon polygon)
    {
        var segments = new List<(Point2 A, Point2 B)>();
        AddRing(segments, polygon.Outer);
        for (int h = 0; h < polygon.HoleCount; h++)
        {
            AddRing(segments, polygon.Hole(h));
        }

        return segments;
    }

    private static void AddRing(List<(Point2 A, Point2 B)> segments, ReadOnlySpan<Point2> ring)
    {
        for (int i = 0; i < ring.Length; i++)
        {
            segments.Add((ring[i], ring[i + 1 == ring.Length ? 0 : i + 1]));
        }
    }

    /// <summary>
    /// 〔Lix ExPolygon.cpp〕端点延伸与删短：
    /// <list type="bullet">
    /// <item>最大宽 maxW = 全部折线宽度的最大值，按原版用 fmaxf 累计（单精度）；</item>
    /// <item>自由端且不在边界上（SCALED_EPSILON = 100 nm 内）的，沿首 / 末段方向向外延 <paramref name="maxWidth"/>，与外环求第一个交点替换该端；
    /// 只有两点的折线以中点代替另一端，免得交到对侧。延长线端点向零截断为整数；</item>
    /// <item>两端替换后，有自由端且长度 &lt; 2·maxW 的折线删去。</item>
    /// </list>
    /// 返回是否删过折线。
    /// </summary>
    private static bool ExtendAndPrune(Polygon polygon, List<ThickChain> chains, double maxWidth)
    {
        double maxW = 0;
        foreach (ThickChain c in chains)
        {
            maxW = MathF.Max((float)maxW, (float)c.MaxWidth());
        }

        bool removed = false;
        for (int i = 0; i < chains.Count; i++)
        {
            ThickChain c = chains[i];
            List<Point2> pts = c.Points;
            Point2 newFront = pts[0];
            Point2 newBack = pts[^1];
            if (c.StartFree && !MedialAxisGeometry.OnBoundary(polygon, newFront, MedialAxisGeometry.ScaledEpsilon))
            {
                (double ox, double oy) = (pts[0].X, pts[0].Y);
                (double ix, double iy) = (pts[1].X, pts[1].Y);
                if (pts.Count == 2)
                {
                    (ix, iy) = ((ox + ix) * 0.5, (oy + iy) * 0.5);
                }

                (double ux, double uy) = Unit(ix - ox, iy - oy);
                ox -= ux * maxWidth;
                oy -= uy * maxWidth;
                var probeA = new Point2(MedialAxisGeometry.Truncate(ox), MedialAxisGeometry.Truncate(oy));
                var probeB = new Point2(MedialAxisGeometry.Truncate(ix), MedialAxisGeometry.Truncate(iy));
                if (MedialAxisGeometry.TryIntersectRing(polygon.Outer, probeA, probeB, out Point2 hit))
                {
                    newFront = hit;
                }
            }

            if (c.EndFree && !MedialAxisGeometry.OnBoundary(polygon, newBack, MedialAxisGeometry.ScaledEpsilon))
            {
                (double ix, double iy) = (pts[^2].X, pts[^2].Y);
                (double ox, double oy) = (pts[^1].X, pts[^1].Y);
                if (pts.Count == 2)
                {
                    (ix, iy) = ((ix + ox) * 0.5, (iy + oy) * 0.5);
                }

                (double ux, double uy) = Unit(ox - ix, oy - iy);
                ox += ux * maxWidth;
                oy += uy * maxWidth;
                var probeA = new Point2(MedialAxisGeometry.Truncate(ix), MedialAxisGeometry.Truncate(iy));
                var probeB = new Point2(MedialAxisGeometry.Truncate(ox), MedialAxisGeometry.Truncate(oy));
                if (MedialAxisGeometry.TryIntersectRing(polygon.Outer, probeA, probeB, out Point2 hit))
                {
                    newBack = hit;
                }
            }

            pts[0] = newFront;
            pts[^1] = newBack;

            if ((c.StartFree || c.EndFree) && c.Length() < maxW * 2)
            {
                chains.RemoveAt(i);
                i--;
                removed = true;
            }
        }

        return removed;
    }

    /// <summary>单位向量；零向量原样返回（Eigen normalized() 语义）。</summary>
    private static (double X, double Y) Unit(double x, double y)
    {
        double n = Math.Sqrt((x * x) + (y * y));
        return n > 0 ? (x / n, y / n) : (x, y);
    }

    /// <summary>〔Lix ExPolygon.cpp〕删过折线后，贪心把首尾相接的折线连起来：对每条（两端都自由的跳过），向后找端点相同的另一条，必要时倒置一方使"本条末点 = 另一条首点"，接上（宽度整段追加，末端自由标记取另一条的），删掉另一条并从头再找。</summary>
    private static void Reconnect(List<ThickChain> chains)
    {
        for (int i = 0; i < chains.Count; i++)
        {
            ThickChain c = chains[i];
            if (c.StartFree && c.EndFree)
            {
                continue;
            }

            for (int j = i + 1; j < chains.Count; j++)
            {
                ThickChain other = chains[j];
                if (c.Last == other.Last)
                {
                    other.Reverse();
                }
                else if (c.First == other.Last)
                {
                    c.Reverse();
                    other.Reverse();
                }
                else if (c.First == other.First)
                {
                    c.Reverse();
                }
                else if (c.Last != other.First)
                {
                    continue;
                }

                c.Points.AddRange(other.Points.GetRange(1, other.Points.Count - 1));
                c.Widths.AddRange(other.Widths);
                c.EndFree = other.EndFree;
                chains.RemoveAt(j);
                j = i;
            }
        }
    }
}
