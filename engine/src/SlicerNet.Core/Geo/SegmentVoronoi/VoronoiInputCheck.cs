using System;
using System.Threading;

namespace SlicerNet.Core.Geo.SegmentVoronoi;

/// <summary>输入检查：线段之间除共享端点外不得相交、重叠或 T 形相接。扫描线检查任意相交（相邻者检验），O(n log n)，整数精确判断。在旋转后的坐标系中进行（各点 x 互异，无竖直线段）。</summary>
internal static class VoronoiInputCheck
{
    /// <param name="px">点 x（旋转后，按 x 严格递增）。</param>
    /// <param name="py">点 y。</param>
    /// <param name="segA">线段左端点（x 较小）的点号。</param>
    /// <param name="segB">线段右端点的点号。</param>
    /// <param name="startOff">各点出发线段在 <paramref name="startList"/> 中的区间起点（长度 点数 + 1）。</param>
    /// <param name="startList">按点归并的出发线段。</param>
    /// <param name="endOff">各点到达线段在 <paramref name="endList"/> 中的区间起点。</param>
    /// <param name="endList">按点归并的到达线段。</param>
    /// <param name="ct">取消。</param>
    public static void Check(long[] px, long[] py, int[] segA, int[] segB, int[] startOff, int[] startList, int[] endOff, int[] endList, CancellationToken ct)
    {
        int ns = segA.Length;
        var tree = new VoronoiOrderedTree<int>(ns + 4);
        var handle = new int[ns];
        int np = px.Length;
        for (int p = 0; p < np; p++)
        {
            if ((p & 1023) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            for (int i = endOff[p]; i < endOff[p + 1]; i++)
            {
                int k = endList[i];
                int h = handle[k];
                int a = tree.Prev(h);
                int b = tree.Next(h);
                tree.Remove(h);
                if (a >= 0 && b >= 0)
                {
                    Test(tree.Value(a), tree.Value(b), px, py, segA, segB);
                }
            }

            for (int i = startOff[p]; i < startOff[p + 1]; i++)
            {
                int k = startList[i];
                int at = -1;
                int h = tree.Root;
                while (h >= 0)
                {
                    if (NewBelow(k, tree.Value(h), p, px, py, segA, segB))
                    {
                        at = h;
                        h = tree.Left(h);
                    }
                    else
                    {
                        h = tree.Right(h);
                    }
                }

                int n = tree.InsertBefore(at, k);
                handle[k] = n;
                int pv = tree.Prev(n);
                int nx = tree.Next(n);
                if (pv >= 0)
                {
                    Test(tree.Value(pv), k, px, py, segA, segB);
                }

                if (nx >= 0)
                {
                    Test(k, tree.Value(nx), px, py, segA, segB);
                }
            }
        }
    }

    private static bool NewBelow(int k, int t, int p, long[] px, long[] py, int[] segA, int[] segB)
    {
        long tx0 = px[segA[t]];
        long ty0 = py[segA[t]];
        long dxt = px[segB[t]] - tx0;
        long dyt = py[segB[t]] - ty0;

        // t 在 x = px[p] 处的 y 与 py[p] 比较：(ty0 − py)·dxt + (px − tx0)·dyt 的符号（dxt > 0）。
        Int128 n = ((Int128)(ty0 - py[p]) * dxt) + ((Int128)(px[p] - tx0) * dyt);
        if (n > 0)
        {
            return true;
        }

        if (n < 0)
        {
            return false;
        }

        if (segA[t] != p)
        {
            throw new ArgumentException("segment endpoint lies on the interior of another segment");
        }

        long dxk = px[segB[k]] - px[p];
        long dyk = py[segB[k]] - py[p];
        Int128 l = (Int128)dyk * dxt;
        Int128 r = (Int128)dyt * dxk;
        if (l == r)
        {
            throw new ArgumentException("overlapping segments");
        }

        return l < r;
    }

    private static void Test(int s, int t, long[] px, long[] py, int[] segA, int[] segB)
    {
        var a0 = new Point2(px[segA[s]], py[segA[s]]);
        var a1 = new Point2(px[segB[s]], py[segB[s]]);
        var b0 = new Point2(px[segA[t]], py[segA[t]]);
        var b1 = new Point2(px[segB[t]], py[segB[t]]);
        SegmentRelation rel = Predicates.ClassifySegments(a0, a1, b0, b1);
        if (rel == SegmentRelation.Disjoint)
        {
            return;
        }

        bool share = segA[s] == segA[t] || segA[s] == segB[t] || segB[s] == segA[t] || segB[s] == segB[t];
        if (rel == SegmentRelation.Touch && share)
        {
            return;
        }

        throw new ArgumentException(rel == SegmentRelation.CollinearOverlap ? "overlapping segments" : "crossing segments");
    }
}
