using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Arcs;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 一条挤出路径上的圆弧段。原版按点下标记录各段（直线 / 圆弧），随折线的反向、裁剪、切分改下标。本库按"圆弧链"登记：每段圆弧连同它覆盖的顶点（原版对圆弧段也做 Douglas–Peucker，留点供擦嘴）。
/// 路径经 P7 旋转、反向、在链外顶点处切开时不需改写；写出器从每个顶点按 <see cref="TryMatch"/> 查链：点列与某条链逐点相同（正向或反向）即写一条 G2 / G3 到链尾，否则写 G1。
/// 裁剪与切分照原版投影到圆上（<see cref="ClipEnd"/>、<see cref="SplitAt"/>、<see cref="SplitAtVertex"/>）；拟合结果由 <see cref="FromFitted"/> 转来。不可变。
/// </summary>
internal sealed class PathArcs
{
    private readonly List<Entry> _entries;
    private readonly Dictionary<Point2, List<int>> _byEndpoint;

    private PathArcs(List<Entry> entries)
    {
        _entries = entries;
        _byEndpoint = new Dictionary<Point2, List<int>>(entries.Count * 2);
        for (int k = 0; k < entries.Count; k++)
        {
            Add(entries[k].Chain[0], k);
            Add(entries[k].Chain[^1], k);
        }
    }

    /// <summary>圆弧段数。</summary>
    public int Count => _entries.Count;

    /// <summary>按登记次序的圆弧段（规范字节用）。</summary>
    public IEnumerable<ArcSegment> Ordered
    {
        get
        {
            foreach (Entry e in _entries)
            {
                yield return e.Arc;
            }
        }
    }

    /// <summary>由折线与其拟合结果取出圆弧链（直线段不登记）；没有圆弧时为 null。</summary>
    public static PathArcs? FromFitted(FittedPolyline polyline)
    {
        ArgumentNullException.ThrowIfNull(polyline);
        List<Entry>? entries = null;
        foreach (PathFittingData d in polyline.FittingResult)
        {
            if (!d.IsArcMove || !d.ArcData.IsValid || d.EndPointIndex <= d.StartPointIndex)
            {
                continue;
            }

            var chain = new Point2[d.EndPointIndex - d.StartPointIndex + 1];
            for (int v = 0; v < chain.Length; v++)
            {
                chain[v] = polyline.Points[d.StartPointIndex + v];
            }

            if (chain[0] != d.ArcData.StartPoint || chain[^1] != d.ArcData.EndPoint)
            {
                continue; // 链端与圆弧端点不符（不应出现）：该段按直线写
            }

            (entries ??= []).Add(new Entry(d.ArcData, chain));
        }

        return entries is null ? null : new PathArcs(entries);
    }

    /// <summary>
    /// 从 <paramref name="pts"/>[<paramref name="i"/>] 起查圆弧链：某条链与 pts[i..end] 逐点相同（正向，或反向时给出反向的圆弧，原版 <c>reverse_arc_path</c>）即返回真。
    /// 闭合路径允许链绕过末点回到首点：<paramref name="end"/> = pts.Length 表示链尾为 pts[0]（闭合段）。
    /// </summary>
    public bool TryMatch(ReadOnlySpan<Point2> pts, bool closed, int i, out ArcSegment arc, out int end)
    {
        arc = default;
        end = -1;
        if (i < 0 || i >= pts.Length || !_byEndpoint.TryGetValue(pts[i], out List<int>? cands))
        {
            return false;
        }

        int n = pts.Length;
        int limit = closed ? n : n - 1; // 链尾下标的上限（闭合时 n 即首点）
        foreach (int k in cands)
        {
            Entry e = _entries[k];
            int len = e.Chain.Length - 1;
            if (i + len > limit)
            {
                continue;
            }

            if (e.Chain[0] == pts[i] && Matches(pts, i, e.Chain, reverse: false))
            {
                arc = e.Arc;
                end = i + len;
                return true;
            }

            if (e.Chain[^1] == pts[i] && Matches(pts, i, e.Chain, reverse: true))
            {
                ArcSegment r = e.Arc;
                if (r.Reverse())
                {
                    arc = r;
                    end = i + len;
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 路径在边 <paramref name="a"/> → <paramref name="b"/> 上的点 <paramref name="end"/> 处结束（接缝间隙按弦长求出的停止点；原版 <c>clip_end</c>）：
    /// 该边落在某条圆弧链内时，停止点改为圆上最近点，并登记从链首到新停止点的圆弧链；原链保留。投影失败（停止点不在弧内）时该段按直线写（原版退回直线段）。不在任何链内时返回本表。
    /// </summary>
    public PathArcs ClipEnd(Point2 a, Point2 b, ref Point2 end)
    {
        if (!FindEdge(a, b, out Entry e, out int at))
        {
            return this;
        }

        ArcSegment arc = e.Arc;
        if (!arc.ClipEnd(end) || arc.EndPoint == arc.StartPoint)
        {
            return this;
        }

        end = arc.EndPoint;
        var chain = new Point2[at + 2];
        Array.Copy(e.Chain, chain, at + 1);
        chain[at + 1] = end;
        return With([new Entry(arc, chain)]);
    }

    /// <summary>
    /// 在边 <paramref name="a"/> → <paramref name="b"/> 内插入点 <paramref name="at"/>（接缝落在边内；原版 <c>split_at</c>）：该边落在某条圆弧链内时，插入点改为圆上最近点，该链在此分成两条；原链保留。
    /// 不在任何链内、或点不在弧内时返回本表。
    /// </summary>
    public PathArcs SplitAt(Point2 a, Point2 b, ref Point2 at)
    {
        if (!FindEdge(a, b, out Entry e, out int k) || !e.Arc.SplitAt(at, out ArcSegment first, out ArcSegment second))
        {
            return this;
        }

        Point2 p = first.EndPoint;
        if (p == e.Chain[k] || p == e.Chain[k + 1])
        {
            return this;
        }

        at = p;
        var head = new Point2[k + 2];
        Array.Copy(e.Chain, head, k + 1);
        head[k + 1] = p;
        var tail = new Point2[e.Chain.Length - k];
        tail[0] = p;
        Array.Copy(e.Chain, k + 1, tail, 1, e.Chain.Length - k - 1);
        return With([new Entry(first, head), new Entry(second, tail)]);
    }

    /// <summary>
    /// 在已有顶点 <paramref name="at"/> 处切开（接缝取在链内部的保留点；原版 <c>split_at_index</c>：前段 clip_end、后段 clip_start 到该点，切点改为圆上最近点）：
    /// 该点是某条链的内部点时，链分成两条，<paramref name="at"/> 改为圆上的点；原链保留。不是任何链的内部点、或投影失败时返回本表。
    /// </summary>
    public PathArcs SplitAtVertex(ref Point2 at)
    {
        foreach (Entry e in _entries)
        {
            for (int k = 1; k + 1 < e.Chain.Length; k++)
            {
                if (e.Chain[k] != at)
                {
                    continue;
                }

                if (!e.Arc.SplitAt(at, out ArcSegment first, out ArcSegment second))
                {
                    return this;
                }

                Point2 p = first.EndPoint;
                var head = new Point2[k + 1];
                Array.Copy(e.Chain, head, k);
                head[k] = p;
                var tail = new Point2[e.Chain.Length - k];
                tail[0] = p;
                Array.Copy(e.Chain, k + 1, tail, 1, e.Chain.Length - k - 1);
                at = p;
                return With([new Entry(first, head), new Entry(second, tail)]);
            }
        }

        return this;
    }

    /// <summary>找含有向边 a → b 的链：给出按 a → b 方向排列的链（反向登记的链连同圆弧一起反向）与 a 在其中的下标。</summary>
    private bool FindEdge(Point2 a, Point2 b, out Entry entry, out int at)
    {
        foreach (Entry e in _entries)
        {
            for (int v = 0; v + 1 < e.Chain.Length; v++)
            {
                if (e.Chain[v] == a && e.Chain[v + 1] == b)
                {
                    entry = e;
                    at = v;
                    return true;
                }

                if (e.Chain[v] == b && e.Chain[v + 1] == a)
                {
                    ArcSegment r = e.Arc;
                    if (!r.Reverse())
                    {
                        break;
                    }

                    var chain = new Point2[e.Chain.Length];
                    for (int u = 0; u < chain.Length; u++)
                    {
                        chain[u] = e.Chain[chain.Length - 1 - u];
                    }

                    entry = new Entry(r, chain);
                    at = chain.Length - 2 - v;
                    return true;
                }
            }
        }

        entry = null!;
        at = -1;
        return false;
    }

    private PathArcs With(Entry[] extra)
    {
        var all = new List<Entry>(_entries.Count + extra.Length);
        all.AddRange(_entries);
        all.AddRange(extra);
        return new PathArcs(all);
    }

    private static bool Matches(ReadOnlySpan<Point2> pts, int i, Point2[] chain, bool reverse)
    {
        int n = pts.Length;
        for (int v = 0; v < chain.Length; v++)
        {
            Point2 c = reverse ? chain[chain.Length - 1 - v] : chain[v];
            if (pts[(i + v) % n] != c)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>规范字节：标记 0xA3、段数、各段的链（点数与各点）、圆心与方向。</summary>
    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteByte(0xA3);
        writer.WriteCount(_entries.Count);
        foreach (Entry e in _entries)
        {
            writer.WritePoints(e.Chain);
            writer.WriteInt64(e.Arc.Center.X);
            writer.WriteInt64(e.Arc.Center.Y);
            writer.WriteByte((byte)e.Arc.Direction);
        }
    }

    /// <summary>平移（圆心、起止点、链同移）。</summary>
    public PathArcs Translate(long dx, long dy)
    {
        var all = new List<Entry>(_entries.Count);
        foreach (Entry e in _entries)
        {
            ArcSegment m = e.Arc;
            m.Center = new Point2(m.Center.X + dx, m.Center.Y + dy);
            m.StartPoint = new Point2(m.StartPoint.X + dx, m.StartPoint.Y + dy);
            m.EndPoint = new Point2(m.EndPoint.X + dx, m.EndPoint.Y + dy);
            var chain = new Point2[e.Chain.Length];
            for (int v = 0; v < chain.Length; v++)
            {
                chain[v] = new Point2(e.Chain[v].X + dx, e.Chain[v].Y + dy);
            }

            all.Add(new Entry(m, chain));
        }

        return new PathArcs(all);
    }

    /// <summary>
    /// 逐点变换（塔旋转）：圆心、起止点、链点都经 <paramref name="f"/>，半径与方向不变，角度与弧长按新端点重算；
    /// 变换后无效的圆弧不登记（该段按直线写）。全部无效时为 null。
    /// </summary>
    public PathArcs? Map(Func<Point2, Point2> f)
    {
        ArgumentNullException.ThrowIfNull(f);
        var all = new List<Entry>(_entries.Count);
        foreach (Entry e in _entries)
        {
            var m = new ArcSegment(f(e.Arc.Center), e.Arc.Radius, f(e.Arc.StartPoint), f(e.Arc.EndPoint), e.Arc.Direction);
            if (!m.IsValid)
            {
                continue;
            }

            all.Add(new Entry(m, Array.ConvertAll(e.Chain, q => f(q))));
        }

        return all.Count == 0 ? null : new PathArcs(all);
    }

    /// <summary>两张表合并；两者都为 null 时为 null。</summary>
    public static PathArcs? Merge(PathArcs? a, PathArcs? b)
    {
        if (a is null || a.Count == 0)
        {
            return b;
        }

        if (b is null || b.Count == 0)
        {
            return a;
        }

        var all = new List<Entry>(a.Count + b.Count);
        all.AddRange(a._entries);
        all.AddRange(b._entries);
        return new PathArcs(all);
    }

    private void Add(Point2 p, int k)
    {
        if (!_byEndpoint.TryGetValue(p, out List<int>? list))
        {
            list = [];
            _byEndpoint[p] = list;
        }

        if (!list.Contains(k))
        {
            list.Add(k);
        }
    }

    private sealed record Entry(ArcSegment Arc, Point2[] Chain);
}
