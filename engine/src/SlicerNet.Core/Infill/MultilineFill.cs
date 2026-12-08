using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 多线填充的偏移复制，照原版行为〔照 Lix FillBase.cpp multiline_fill〕：
/// n = <c>fill_multiline</c> &gt; 1 时，把稀疏中心线（开放折线，也可首尾相同）整体偏置成若干圈闭合轮廓——n 为奇数时保留中心线，
/// 另取偏置量 s、2s、…、⌊n/2⌋·s；n 为偶数时不留中心线，偏置量 s/2、3s/2、…（共 n/2 圈）。每个偏置量对全部线一次偏置
/// （圆角连接、圆头，结果为各线带之并的边界环，外环与孔环都取），每个环首尾相接成闭合折线输出；少于 3 个顶点的环丢弃。
/// 输出次序：先中心线（奇数时），再按偏置量从小到大，每个偏置量内按环序。已知差异：圆弧顶点数按本模块偏置的取法（内接，容差 0.002·δ），
/// 环的起点与环序取本模块的规范形式（原版取库的输出），裁剪时环在起点处多出的断点位置因此不同。
/// </summary>
internal static class MultilineFill
{
    /// <summary>原版 <c>fill_multiline</c> 的取值范围（min 1、max 10）〔照 Lix PrintConfig.cpp〕。</summary>
    internal const int MaxLines = 10;

    /// <summary>
    /// 返回中心线与偏置环；<paramref name="lines"/> ≤ 1 时原样返回 <paramref name="polylines"/>。<paramref name="spacingNm"/> 为线距 s（nm）。
    /// </summary>
    internal static List<Point2[]> Apply(List<Point2[]> polylines, int lines, long spacingNm, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(polylines);
        if (lines <= 1)
        {
            return polylines;
        }

        var source = new List<Point2[]>(polylines.Count);
        foreach (Point2[] pl in polylines)
        {
            if (pl.Length >= 2)
            {
                source.Add(pl);
            }
        }

        var result = new List<Point2[]>(source.Count * lines);
        if (source.Count == 0)
        {
            return result;
        }

        int rings = lines / 2;
        bool odd = lines % 2 != 0;
        if (odd)
        {
            result.AddRange(source); // 中心线（偏置量 0）
        }

        for (int i = 0; i < rings; i++)
        {
            ct.ThrowIfCancellationRequested();

            // 奇数：(i + 1)·s；偶数：(i + ½)·s，精确值一次取整。
            long delta = odd ? (i + 1) * spacingNm : (long)Numerics.Rounding.HalfUp(((2 * (Int128)i) + 1) * spacingNm, 2);
            if (delta <= 0)
            {
                continue;
            }

            var options = new OffsetOptions
            {
                Region = new RegionOptions { CancellationToken = ct },
                Join = JoinKind.Round,
                MiterLimit = 2.0,
                ArcTolerance = Math.Max(1, (long)Numerics.Rounding.HalfUp(2 * (Int128)delta, 1000)), // 原版 Clipper2 缺省 0.002·δ
                ArcSide = ArcSide.Inscribed, // 原版圆弧顶点在圆上（弦在圆内）
            };
            PolygonSet band = RegionOps.OffsetPolylines(PolylineInput.FromLines(source), delta, EndKind.Round, options);
            foreach (Point2[] ring in InfillGeometry.Rings(band))
            {
                if (ring.Length < 3)
                {
                    continue;
                }

                var closed = new Point2[ring.Length + 1];
                Array.Copy(ring, closed, ring.Length);
                closed[^1] = ring[0];
                result.Add(closed);
            }
        }

        return result;
    }
}
