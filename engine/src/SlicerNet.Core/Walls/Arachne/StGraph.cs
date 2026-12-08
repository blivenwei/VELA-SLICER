using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Walls.Arachne;

internal enum StEdgeType : byte
{
    Normal = 0,
    ExtraVd = 1,
    TransitionEnd = 2,
}

internal sealed record TransitionMiddle(long Pos, int LowerBeadCount, long FeatureRadius);

internal readonly record struct TransitionEnd(long Pos, int LowerBeadCount, bool IsLowerEnd);

internal sealed class BeadingPropagation(Beading beading)
{
    public Beading Beading = beading;
    public long DistToBottomSource;
    public long DistFromTopSource;
    public bool IsUpwardPropagatedOnly;

    public BeadingPropagation Copy() => new(Beading.Clone()) { DistToBottomSource = DistToBottomSource, DistFromTopSource = DistFromTopSource, IsUpwardPropagatedOnly = IsUpwardPropagatedOnly };

    public void AssignFrom(BeadingPropagation o)
    {
        Beading = o.Beading.Clone();
        DistToBottomSource = o.DistToBottomSource;
        DistFromTopSource = o.DistFromTopSource;
        IsUpwardPropagatedOnly = o.IsUpwardPropagatedOnly;
    }
}

internal sealed class StNode(Point2 p)
{
    public Point2 P = p;
    public long R = -1;
    public long BeadCount = -1;
    public float TransitionRatio;
    public BeadingPropagation? Beading;
    public StEdge? Incident;

    // 原版 std::list 中的次序（前插 / 后插 / 删除）。
    internal StNode? ListPrev;
    internal StNode? ListNext;

    public StNode CloneData() => new(P) { R = R, BeadCount = BeadCount, TransitionRatio = TransitionRatio, Beading = Beading, Incident = Incident };

    /// <summary>中央出边多于 2 条。</summary>
    public bool IsMultiIntersection()
    {
        int count = 0;
        StEdge? e = Incident;
        do
        {
            if (e is null)
            {
                return false;
            }

            if (e.IsCentral)
            {
                count++;
            }

            e = e.Twin!.Next;
        }
        while (e != Incident);
        return count > 2;
    }

    public bool IsCentral()
    {
        StEdge e = Incident!;
        do
        {
            if (e.IsCentral)
            {
                return true;
            }

            if (e.Twin is null)
            {
                return false;
            }

            e = e.Twin.Next!;
        }
        while (e != Incident);
        return false;
    }

    /// <summary>不在边界上，且没有可向上的出边。</summary>
    public bool IsLocalMaximum(bool strict = false)
    {
        if (R == 0)
        {
            return false;
        }

        StEdge e = Incident!;
        do
        {
            if (e.CanGoUp(strict))
            {
                return false;
            }

            if (e.Twin is null)
            {
                return false;
            }

            if (e.Twin.Next is null)
            {
                return false;
            }

            e = e.Twin.Next;
        }
        while (e != Incident);
        return true;
    }
}

internal sealed class StEdge(StEdgeType type)
{
    public StEdgeType Type = type;
    public StEdge? Twin;
    public StEdge? Next;
    public StEdge? Prev;
    public StNode From = null!;
    public StNode To = null!;

    /// <summary>−1 未定，0 否，1 是。</summary>
    public sbyte Central = -1;

    public LinkedList<TransitionMiddle>? Transitions;
    public List<TransitionEnd>? TransitionEnds;
    public List<Junction>? Junctions;

    internal StEdge? ListPrev;
    internal StEdge? ListNext;

    public bool IsCentral => Central == 1;

    public bool CentralIsSet => Central != -1;

    public void SetCentral(bool b) => Central = b ? (sbyte)1 : (sbyte)0;

    public bool HasTransitions(bool ignoreEmpty = false) => Transitions is not null && (ignoreEmpty || Transitions.Count > 0);

    public bool HasTransitionEnds(bool ignoreEmpty = false) => TransitionEnds is not null && (ignoreEmpty || TransitionEnds.Count > 0);

    public bool HasJunctions(bool ignoreEmpty = false) => Junctions is not null && (ignoreEmpty || Junctions.Count > 0);

    public long Length => ArachneMath.Dist(To.P, From.P);

    public bool CanGoUp(bool strict = false)
    {
        if (To.R > From.R)
        {
            return true;
        }

        if (To.R < From.R || strict)
        {
            return false;
        }

        for (StEdge? o = Next; o != Twin; o = o!.Twin!.Next)
        {
            if (o!.CanGoUp())
            {
                return true;
            }

            if (o.Twin is null)
            {
                return false;
            }

            if (o.Twin.Next is null)
            {
                return true;
            }
        }

        return false;
    }

    public bool IsUpward()
    {
        if (To.R > From.R)
        {
            return true;
        }

        if (To.R < From.R)
        {
            return false;
        }

        long? forward = DistToGoUp();
        long? backward = Twin!.DistToGoUp();
        if (forward is long f && backward is long b)
        {
            return f < b;
        }

        if (forward is not null)
        {
            return true;
        }

        if (backward is not null)
        {
            return false;
        }

        return To.P < From.P;
    }

    public long? DistToGoUp()
    {
        if (To.R > From.R)
        {
            return 0;
        }

        if (To.R < From.R)
        {
            return null;
        }

        long? ret = null;
        for (StEdge? o = Next; o != Twin; o = o!.Twin!.Next)
        {
            long? d = o!.DistToGoUp();
            if (d is long dv)
            {
                ret = ret is long r ? Math.Min(r, dv) : dv;
            }

            if (o.Twin is null)
            {
                return null;
            }

            if (o.Twin.Next is null)
            {
                return 0;
            }
        }

        return ret is long rv ? rv + Length : null;
    }

    /// <summary>沿 next 走到头再取孪生；绕回自己时为 null。</summary>
    public StEdge? GetNextUnconnected()
    {
        StEdge result = this;
        while (result.Next is not null)
        {
            result = result.Next;
            if (result == this)
            {
                return null;
            }
        }

        return result.Twin;
    }
}

/// <summary>
/// 中轴图。结点、半边各放一条双向链表，保持原版 std::list 的次序语义：前插、后插、删除；遍历中途后插的元素会被同一轮遍历访问到。
/// </summary>
internal sealed class StGraph
{
    public StNode? NodeHead;
    public StNode? NodeTail;
    public StEdge? EdgeHead;
    public StEdge? EdgeTail;
    public int EdgeCount;

    public StNode AddNodeFront(Point2 p)
    {
        var n = new StNode(p) { ListNext = NodeHead };
        if (NodeHead is null)
        {
            NodeTail = n;
        }
        else
        {
            NodeHead.ListPrev = n;
        }

        NodeHead = n;
        return n;
    }

    public StNode AddNodeBack(StNode n)
    {
        n.ListPrev = NodeTail;
        n.ListNext = null;
        if (NodeTail is null)
        {
            NodeHead = n;
        }
        else
        {
            NodeTail.ListNext = n;
        }

        NodeTail = n;
        return n;
    }

    public void RemoveNode(StNode n)
    {
        if (n.ListPrev is null)
        {
            NodeHead = n.ListNext;
        }
        else
        {
            n.ListPrev.ListNext = n.ListNext;
        }

        if (n.ListNext is null)
        {
            NodeTail = n.ListPrev;
        }
        else
        {
            n.ListNext.ListPrev = n.ListPrev;
        }

        n.ListPrev = n.ListNext = null;
    }

    public StEdge AddEdgeFront(StEdgeType type = StEdgeType.Normal)
    {
        var e = new StEdge(type) { ListNext = EdgeHead };
        if (EdgeHead is null)
        {
            EdgeTail = e;
        }
        else
        {
            EdgeHead.ListPrev = e;
        }

        EdgeHead = e;
        EdgeCount++;
        return e;
    }

    public StEdge AddEdgeBack(StEdgeType type = StEdgeType.Normal)
    {
        var e = new StEdge(type) { ListPrev = EdgeTail };
        if (EdgeTail is null)
        {
            EdgeHead = e;
        }
        else
        {
            EdgeTail.ListNext = e;
        }

        EdgeTail = e;
        EdgeCount++;
        return e;
    }

    public StEdge? RemoveEdge(StEdge e)
    {
        StEdge? next = e.ListNext;
        if (e.ListPrev is null)
        {
            EdgeHead = e.ListNext;
        }
        else
        {
            e.ListPrev.ListNext = e.ListNext;
        }

        if (e.ListNext is null)
        {
            EdgeTail = e.ListPrev;
        }
        else
        {
            e.ListNext.ListPrev = e.ListPrev;
        }

        e.ListPrev = e.ListNext = null;
        EdgeCount--;
        return next;
    }

    public void MakeRib(ref StEdge prevEdge, Point2 startSource, Point2 endSource)
    {
        ArachneMath.ProjectInfinite(startSource, endSource, prevEdge.To.P, out Point2 p);
        prevEdge.To.R = ArachneMath.Dist(prevEdge.To.P, p);
        StNode node = AddNodeFront(p);
        node.R = 0;
        StEdge forth = AddEdgeFront(StEdgeType.ExtraVd);
        StEdge back = AddEdgeFront(StEdgeType.ExtraVd);
        prevEdge.Next = forth;
        forth.Prev = prevEdge;
        forth.From = prevEdge.To;
        forth.To = node;
        forth.Twin = back;
        back.Twin = forth;
        back.From = node;
        back.To = prevEdge.To;
        node.Incident = back;
        prevEdge = back;
    }

    public (StEdge First, StEdge Second) InsertRib(StEdge edge, StNode mid)
    {
        StEdge? before = edge.Prev;
        StEdge? after = edge.Next;
        StNode nodeBefore = edge.From;
        StNode nodeAfter = edge.To;
        (Point2 sa, Point2 sb) = GetSource(edge);
        ArachneMath.ProjectSegment(sa, sb, mid.P, out Point2 px);
        mid.R = ArachneMath.Dist(mid.P, px);
        mid.TransitionRatio = 0;
        StNode source = AddNodeBack(new StNode(px));
        source.R = 0;
        StEdge first = edge;
        StEdge second = AddEdgeBack();
        StEdge outward = AddEdgeBack(StEdgeType.TransitionEnd);
        StEdge inward = AddEdgeBack(StEdgeType.TransitionEnd);
        if (before is not null)
        {
            before.Next = first;
        }

        first.Next = outward;
        outward.Next = null;
        inward.Next = second;
        second.Next = after;
        if (after is not null)
        {
            after.Prev = second;
        }

        second.Prev = inward;
        inward.Prev = null;
        outward.Prev = first;
        first.Prev = before;
        first.To = mid;
        outward.To = source;
        inward.To = mid;
        second.To = nodeAfter;
        first.From = nodeBefore;
        outward.From = mid;
        inward.From = source;
        second.From = mid;
        nodeBefore.Incident = first;
        mid.Incident = outward;
        source.Incident = inward;
        if (after is not null)
        {
            nodeAfter.Incident = after;
        }

        first.SetCentral(true);
        outward.SetCentral(false);
        inward.SetCentral(false);
        second.SetCentral(true);
        outward.Twin = inward;
        inward.Twin = outward;
        first.Twin = null;
        second.Twin = null;
        return (first, second);
    }

    public StEdge InsertNode(StEdge edge, Point2 mid, long midBeadCount)
    {
        StNode midNode = AddNodeBack(new StNode(mid));
        StEdge twin = edge.Twin!;
        edge.Twin = null;
        twin.Twin = null;
        (StEdge firstIn, StEdge lastIn) = InsertRib(edge, midNode);
        (StEdge firstTwin, StEdge lastTwin) = InsertRib(twin, midNode);
        firstIn.Twin = lastTwin;
        lastTwin.Twin = firstIn;
        lastIn.Twin = firstTwin;
        firstTwin.Twin = lastIn;
        midNode.BeadCount = midBeadCount;
        return lastIn;
    }

    public static (Point2 A, Point2 B) GetSource(StEdge edge)
    {
        StEdge f = edge;
        while (f.Prev is not null)
        {
            f = f.Prev;
        }

        StEdge t = edge;
        while (t.Next is not null)
        {
            t = t.Next;
        }

        return (f.From.P, t.To.P);
    }

    /// <summary>塌掉单元中间过短的边与两侧过短的单元（snap_dist = 5 nm）。</summary>
    public void CollapseSmallEdges(long snapDist = 5)
    {
        bool ShouldCollapse(StNode a, StNode b) => ArachneMath.ShorterThen(ArachneMath.Sub(a.P, b.P), snapDist);
        StEdge? it = EdgeHead;
        while (it is not null)
        {
            if (it.Prev is not null)
            {
                it = it.ListNext;
                continue;
            }

            StEdge quadStart = it;
            StEdge quadEnd = quadStart;
            while (quadEnd.Next is not null)
            {
                quadEnd = quadEnd.Next;
            }

            StEdge? quadMid = quadStart.Next == quadEnd ? null : quadStart.Next;
            bool updated = false;
            if (quadMid is not null && ShouldCollapse(quadMid.From, quadMid.To))
            {
                if (quadMid.Twin is null)
                {
                    // 原版此处 continue 不前进迭代器；照其意图跳过本单元。
                    it = it.ListNext;
                    continue;
                }

                int count = 0;
                for (StEdge? e3 = quadEnd; e3 is not null && e3 != quadMid.Twin; e3 = e3.Twin!.Next)
                {
                    e3.From = quadMid.From;
                    e3.Twin!.To = quadMid.From;
                    if (++count > 1000)
                    {
                        break;
                    }
                }

                if (quadMid.From.Incident == quadMid)
                {
                    quadMid.From.Incident = quadMid.Twin.Next ?? quadMid.Prev!.Twin;
                }

                RemoveNode(quadMid.To);
                quadMid.Prev!.Next = quadMid.Next;
                quadMid.Next!.Prev = quadMid.Prev;
                quadMid.Twin.Next!.Prev = quadMid.Twin.Prev;
                quadMid.Twin.Prev!.Next = quadMid.Twin.Next;
                SafelyRemove(quadMid.Twin, ref it, ref updated);
                SafelyRemove(quadMid, ref it, ref updated);
            }

            if (ShouldCollapse(quadStart.From, quadEnd.To) && ShouldCollapse(quadStart.To, quadEnd.From))
            {
                quadStart.Twin!.To = quadEnd.To;
                quadEnd.To.Incident = quadEnd.Twin;
                if (quadEnd.From.Incident == quadEnd)
                {
                    quadEnd.From.Incident = quadEnd.Twin!.Next ?? quadEnd.Prev!.Twin;
                }

                RemoveNode(quadStart.From);
                quadStart.Twin.Twin = quadEnd.Twin;
                quadEnd.Twin!.Twin = quadStart.Twin;
                SafelyRemove(quadStart, ref it, ref updated);
                SafelyRemove(quadEnd, ref it, ref updated);
            }

            if (!updated)
            {
                it = it!.ListNext;
            }
        }
    }

    private void SafelyRemove(StEdge e, ref StEdge? current, ref bool updated)
    {
        if (current is not null && e == current)
        {
            current = RemoveEdge(e);
            updated = true;
        }
        else
        {
            RemoveEdge(e);
        }
    }

    public IEnumerable<StEdge> Edges()
    {
        for (StEdge? e = EdgeHead; e is not null; e = e.ListNext)
        {
            yield return e;
        }
    }
}
