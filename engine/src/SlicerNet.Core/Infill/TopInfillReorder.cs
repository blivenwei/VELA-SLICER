using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.SegmentVoronoi;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 顶面填充线重排（试验）〔照 Snapmaker Orca v2.4.2-alpha FillBase.cpp：LINE_WIDTH、匿名命名空间 top_reorder_scan_angle / rotate / split_rows / chain_rows
/// / merge_chains 与 reorder_top_infill_polylines〕，逐行直译：
/// 只改折线次序（点经两次旋转取整，可能各差 1 nm），不改方向；少于 2 点的折线丢弃；分行全空时原样返回。
/// 原版绕物体坐标原点旋转，本引擎绕实例锚点 P_I（同 <see cref="LixFillFrame"/> 的口径）：旋转前减、转回后加。
/// 开关为我方自加的宿主键 <see cref="Key"/>（缺省 0，原版无此键，恒开）。
/// </summary>
internal static class TopInfillReorder
{
    /// <summary>我方自加的开关键（应用只在调试模式下给出）。</summary>
    public const string Key = "u1tco_top_infill_reorder";

    private const int LineWidth = 520; // #define LINE_WIDTH 520
    private const int VerticalTol = 10;
    private const int RowJoinTol = 10;
    private const int AdjacentRowTol = 20;
    private const long RowSplitGap = 1800000;
    private const long RowAsymmetryGap = 2000000;
    private const long RowEndpointGap = 2800 * 1000;

    /// <summary>
    /// reorder_top_infill_polylines。<paramref name="fillAngle"/> 为原版 <c>Fill::angle</c>（float 弧度，未加逐层角与末尾 π/2），
    /// <paramref name="scaleWidth"/> 为 <c>params.flow.width() / 0.45f</c>（float）。返回新列表；不重排时返回 <paramref name="polylines"/> 本身。
    /// </summary>
    internal static List<Point2[]> Reorder(List<Point2[]> polylines, float fillAngle, float scaleWidth, Point2 origin)
    {
        if (polylines.Count == 0)
        {
            return polylines;
        }

        double rotAngle = ScanAngle(polylines, fillAngle, origin);
        List<List<Point2>> rows = SplitRows(Rotate(polylines, -rotAngle, origin), scaleWidth);
        if (rows.Count == 0)
        {
            return polylines;
        }

        // 原版 std::sort（不稳定）；这里取稳定排序，首点 y 相同的行在 > 16（libstdc++）/ 32（MSVC）行时次序可能不同。
        Collections.StableSort.Sort(rows, Comparer<List<Point2>>.Create(static (a, b) => a[0].Y.CompareTo(b[0].Y)));

        List<List<int>> chains = ChainRows(rows, scaleWidth);
        List<List<int>> merged = MergeChains(chains, rows, scaleWidth);

        double c = Math.Cos(rotAngle), s = Math.Sin(rotAngle);
        var back = new Point2[rows.Count][];
        for (int i = 0; i < rows.Count; i++)
        {
            List<Point2> row = rows[i];
            var pts = new Point2[row.Count];
            for (int k = 0; k < pts.Length; k++)
            {
                double x = row[k].X, y = row[k].Y;
                pts[k] = new Point2(MedialAxisGeometry.RoundHalfAway((c * x) - (s * y)) + origin.X, MedialAxisGeometry.RoundHalfAway((s * x) + (c * y)) + origin.Y);
            }

            back[i] = pts;
        }

        var used = new bool[rows.Count];
        var result = new List<Point2[]>(rows.Count);
        foreach (List<int> chain in merged)
        {
            foreach (int idx in chain)
            {
                if (!used[idx])
                {
                    used[idx] = true;
                    result.Add(back[idx]);
                }
            }
        }

        return result;
    }

    internal static double ScanAngle(List<Point2[]> polylines, float fillAngle, Point2 origin)
    {
        if (polylines.Count == 0 || polylines[0].Length < 2)
        {
            return fillAngle;
        }

        double a = -(double)fillAngle;
        double c = Math.Cos(a), s = Math.Sin(a);
        double x1 = polylines[0][0].X - (double)origin.X, y1 = polylines[0][0].Y - (double)origin.Y;
        double x2 = polylines[0][1].X - (double)origin.X, y2 = polylines[0][1].Y - (double)origin.Y;
        double ry1 = (s * x1) + (c * y1);
        double ry2 = (s * x2) + (c * y2);
        return Math.Abs(ry1 - ry2) < VerticalTol ? fillAngle
            : fillAngle < Math.PI / 2.0 ? fillAngle + (Math.PI / 2.0) : fillAngle - (Math.PI / 2.0);
    }

    /// <summary>top_reorder_rotate：逐点 Point(double, double) 即 std::round（半数远离零）。</summary>
    internal static List<List<Point2>> Rotate(List<Point2[]> polylines, double angle, Point2 origin)
    {
        double c = Math.Cos(angle), s = Math.Sin(angle);
        var result = new List<List<Point2>>(polylines.Count);
        foreach (Point2[] src in polylines)
        {
            var dst = new List<Point2>(src.Length);
            foreach (Point2 p in src)
            {
                double x = p.X - (double)origin.X, y = p.Y - (double)origin.Y;
                dst.Add(new Point2(MedialAxisGeometry.RoundHalfAway((c * x) - (s * y)), MedialAxisGeometry.RoundHalfAway((s * x) + (c * y))));
            }

            result.Add(dst);
        }

        return result;
    }

    /// <summary>
    /// top_reorder_split_rows。拆行分支（<c>cur = Polyline()</c>）条件中 d2 恒等于 d1，永不成立（死代码），照样翻译。
    /// </summary>
    internal static List<List<Point2>> SplitRows(List<List<Point2>> scanLines, float scaleWidth)
    {
        var rows = new List<List<Point2>>();
        float joinTol = RowJoinTol * scaleWidth;
        foreach (List<Point2> line in scanLines)
        {
            var cur = new List<Point2>();
            rows.Add(cur);
            if (line.Count < 2)
            {
                continue;
            }

            for (int j = 0; j < line.Count; ++j)
            {
                if (j == 0)
                {
                    cur.Add(line[j]);
                    cur.Add(line[j + 1]);
                    ++j;
                    continue;
                }
                else if (j == line.Count - 1)
                {
                    cur.Add(line[j]);
                    continue;
                }

                long distY = Math.Abs(line[j].Y - line[j + 1].Y);
                if ((float)distY < joinTol)
                {
                    cur.Add(line[j]);
                    cur.Add(line[j + 1]);
                    if (cur.Count >= 2)
                    {
                        long d1 = Math.Abs(line[j].X - line[j + 1].X);
                        long d2 = Math.Abs(cur[^1].X - cur[^2].X);
                        long lo = Math.Min(Math.Min(line[j].X, line[j + 1].X), Math.Min(cur[^1].X, cur[^2].X));
                        long hi = Math.Max(Math.Max(line[j].X, line[j + 1].X), Math.Max(cur[^1].X, cur[^2].X));
                        long d = Math.Abs(hi - lo);
                        if (d >= d1 + d2 + RowSplitGap || Math.Abs(d1 - d2) > RowAsymmetryGap)
                        {
                            // 原版 cur = Polyline()：清空本行（rows 里那一项随之清空），之后的点接进同一项。
                            cur.Clear();
                        }
                    }

                    ++j;
                }
                else
                {
                    cur.Add(line[j]);
                }
            }
        }

        rows.RemoveAll(static p => p.Count < 2);
        return rows;
    }

    /// <summary>top_reorder_chain_rows：rows 须已按首点 y 升序。</summary>
    internal static List<List<int>> ChainRows(List<List<Point2>> rows, float scaleWidth)
    {
        double rowTol = (double)(float)(LineWidth * scaleWidth) * 1000.0;
        float adjacentTol = AdjacentRowTol * scaleWidth;
        var marked = new bool[rows.Count];
        var chains = new List<List<int>>();
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Count < 2)
            {
                marked[i] = true;
            }
        }

        int indexPtr = -1;
        for (int i = 0; i < rows.Count; i++)
        {
            if (!marked[i])
            {
                indexPtr = i;
                break;
            }
        }

        if (indexPtr < 0)
        {
            return chains;
        }

        marked[indexPtr] = true;
        chains.Add([indexPtr]);
        var candidates = new List<int>();
        var candidateRows = new List<int>();
        var matched = new List<int>();
        while (true)
        {
            candidates.Clear();
            candidateRows.Clear();
            List<Point2> tailRow = rows[indexPtr];
            for (int i = 0; i < rows.Count; i++)
            {
                if (marked[i])
                {
                    continue;
                }

                int pi = 0;
                for (int j = 0; j < rows[i].Count - 1; j++)
                {
                    if ((float)Math.Abs(rows[i][j].Y - rows[i][j + 1].Y) < adjacentTol)
                    {
                        pi = j;
                        break;
                    }
                }

                if ((double)Math.Abs(rows[i][pi].Y - tailRow[^1].Y) < rowTol)
                {
                    candidateRows.Add(pi);
                    candidates.Add(i);
                }
            }

            int pSize = tailRow.Count;
            long left = tailRow[^1].X;
            long right = tailRow[^2].X;
            if (pSize >= 4)
            {
                if ((float)Math.Abs(tailRow[pSize - 3].Y - tailRow[pSize - 4].Y) < adjacentTol)
                {
                    long x1Lo = Math.Min(tailRow[pSize - 1].X, tailRow[pSize - 2].X), x1Hi = Math.Max(tailRow[pSize - 1].X, tailRow[pSize - 2].X);
                    long x2Lo = Math.Min(tailRow[pSize - 3].X, tailRow[pSize - 4].X), x2Hi = Math.Max(tailRow[pSize - 3].X, tailRow[pSize - 4].X);
                    long tailSpan = Math.Abs(tailRow[^1].X - tailRow[^2].X);
                    if (Math.Abs(x1Lo - x2Lo) > RowEndpointGap && Math.Abs(x1Lo - x2Lo) > tailSpan)
                    {
                        left = Math.Min(x1Lo, x2Lo);
                        right = Math.Max(x1Lo, x2Lo);
                    }

                    if (Math.Abs(x1Hi - x2Hi) > RowEndpointGap && Math.Abs(x1Hi - x2Hi) > tailSpan)
                    {
                        left = Math.Min(x1Hi, x2Hi);
                        right = Math.Max(x1Hi, x2Hi);
                    }
                }
            }

            matched.Clear();
            for (int i = 0; i < candidates.Count; i++)
            {
                List<Point2> row = rows[candidates[i]];
                int pi = candidateRows[i];
                long bs = Math.Abs(row[pi].X - row[pi + 1].X);
                long ts = Math.Abs(left - right);
                long lo = Math.Min(Math.Min(row[pi].X, row[pi + 1].X), Math.Min(left, right));
                long hi = Math.Max(Math.Max(row[pi].X, row[pi + 1].X), Math.Max(left, right));
                long dd = hi - lo;
                if (dd < bs + ts && (bs - ts) < ts)
                {
                    matched.Add(candidates[i]);
                }
            }

            int index = -1;
            long maxXSpan = long.MinValue;
            foreach (int i in matched)
            {
                long xSpan = Math.Abs(rows[i][0].X - rows[i][1].X);
                if (xSpan > maxXSpan)
                {
                    index = i;
                    maxXSpan = xSpan;
                }
            }

            if (index != -1)
            {
                chains[^1].Add(index);
                marked[index] = true;
                indexPtr = index;
            }

            bool done = true;
            for (int i = 0; i < rows.Count; i++)
            {
                if (!marked[i])
                {
                    if (index == -1)
                    {
                        indexPtr = i;
                        chains.Add([i]);
                        marked[i] = true;
                    }

                    done = false;
                    break;
                }
            }

            if (done)
            {
                break;
            }
        }

        return chains;
    }

    /// <summary>top_reorder_merge_chains：首点 / 末点 y 照原版转 float 后相减（float 精度）。</summary>
    internal static List<List<int>> MergeChains(List<List<int>> chains, List<List<Point2>> rows, float scaleWidth)
    {
        double rowTol = (double)(float)(LineWidth * scaleWidth) * 1000.0;
        var merged = new List<List<int>>();
        var consumed = new bool[chains.Count];
        for (int i = 0; i < chains.Count; i++)
        {
            bool spliced = false;
            for (int n = 0; n < chains[i].Count && !spliced; n++)
            {
                List<Point2> head = rows[chains[i][n]];
                if (head.Count < 2)
                {
                    continue;
                }

                for (int j = 0; j < chains.Count; j++)
                {
                    if (i == j || consumed[j] || rows[chains[j][^1]].Count < 2)
                    {
                        continue;
                    }

                    float by = head[0].Y;
                    List<Point2> tail = rows[chains[j][^1]];
                    float ty = tail[^1].Y;
                    float dy = by - ty;
                    if (dy < rowTol && dy > 0)
                    {
                        long bs = Math.Abs(head[0].X - head[1].X);
                        long ts = Math.Abs(tail[^1].X - tail[^2].X);
                        long lo = Math.Min(Math.Min(head[0].X, head[1].X), Math.Min(tail[^1].X, tail[^2].X));
                        long hi = Math.Max(Math.Max(head[0].X, head[1].X), Math.Max(tail[^1].X, tail[^2].X));
                        if (hi - lo < bs + ts)
                        {
                            consumed[j] = true;
                            merged.Add(chains[i].GetRange(0, n));
                            merged.Add([.. chains[j]]);
                            merged.Add(chains[i].GetRange(n, chains[i].Count - n));
                            spliced = true;
                            break;
                        }
                    }
                }
            }

            if (!spliced && !consumed[i])
            {
                merged.Add(chains[i]);
            }
        }

        return merged;
    }
}
