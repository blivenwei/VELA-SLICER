using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill.Lightning;

/// <summary>
/// 闪电树的一个节点〔照 Lix TreeNode.cpp，读码后自写〕：位置、父子关系、"上次落地点"。
/// 修剪、拉直、对齐到下层轮廓、换根、转折线的取舍照原版（距离一律截断为整数、子节点按加入次序）。
/// </summary>
internal sealed class LightningNode
{
    public LightningNode(Point2 p, Point2? lastGround = null)
    {
        P = p;
        LastGround = lastGround;
    }

    public Point2 P { get; set; }

    public bool IsRoot { get; private set; } = true;

    public LightningNode? Parent { get; private set; }

    public List<LightningNode> Children { get; } = [];

    /// <summary>上次落地点：根在上一层所落的边界点，换根时用来把下层的树接回同一处。</summary>
    public Point2? LastGround { get; private set; }

    /// <summary>加权距离：价数（非根计 1 + 子数）在 1～3 时减 4R，鼓励接到分支少的节点上。</summary>
    public long WeightedDistance(Point2 unsupported, long radius)
    {
        int valence = (IsRoot ? 0 : 1) + Children.Count;
        long boost = valence is > 0 and < 4 ? 4 * radius : 0;
        return LightningSupport.Norm(P.X - unsupported.X, P.Y - unsupported.Y) - boost;
    }

    /// <summary>给定节点是本节点或其后代。</summary>
    public bool HasOffspring(LightningNode node)
    {
        if (ReferenceEquals(node, this))
        {
            return true;
        }

        foreach (LightningNode c in Children)
        {
            if (c.HasOffspring(node))
            {
                return true;
            }
        }

        return false;
    }

    public LightningNode AddChild(Point2 p) => AddChild(new LightningNode(p));

    public LightningNode AddChild(LightningNode child)
    {
        Children.Add(child);
        child.Parent = this;
        child.IsRoot = false;
        return child;
    }

    /// <summary>先序遍历本子树。</summary>
    public void VisitNodes(Action<LightningNode> visit)
    {
        visit(this);
        foreach (LightningNode c in Children)
        {
            c.VisitNodes(visit);
        }
    }

    /// <summary>本子树全部节点所在点的包围盒。</summary>
    public void MergeExtents(ref LightningBox box)
    {
        foreach (LightningNode c in Children)
        {
            c.MergeExtents(ref box);
        }

        box.Merge(P);
    }

    /// <summary>把本树传到下一层：复制、修剪、拉直、对齐到下层轮廓；保留的根加入 <paramref name="next"/>（对齐中断开的子树先于它加入）。</summary>
    public void PropagateTo(List<LightningNode> next, IReadOnlyList<Point2[]> outlines, LightningGrid grid, long prune, long smooth, long maxColinear, in LightningCrossing crossing)
    {
        LightningNode below = DeepCopy();
        below.Prune(prune);
        below.Straighten(smooth, maxColinear);
        if (below.Realign(outlines, grid, next, crossing))
        {
            next.Add(below);
        }
    }

    /// <summary>复制子树；根的上次落地点为原值，没有时取根位置。</summary>
    private LightningNode DeepCopy()
    {
        var copy = new LightningNode(P) { IsRoot = IsRoot };
        if (IsRoot)
        {
            copy.LastGround = LastGround ?? P;
        }

        foreach (LightningNode c in Children)
        {
            LightningNode child = c.DeepCopy();
            child.Parent = copy;
            copy.Children.Add(child);
        }

        return copy;
    }

    /// <summary>换根：从本节点到原根逐级反转父子关系；<paramref name="newParent"/> 非空时本节点挂到它下面（并从子列表去掉它），否则本节点成为根。</summary>
    public void Reroot(LightningNode? newParent = null)
    {
        if (!IsRoot)
        {
            LightningNode old = Parent!;
            old.Reroot(this);
            Children.Add(old);
        }

        if (newParent is not null)
        {
            Children.RemoveAll(c => ReferenceEquals(c, newParent));
            IsRoot = false;
            Parent = newParent;
        }
        else
        {
            IsRoot = true;
            Parent = null;
        }
    }

    /// <summary>本子树中离 <paramref name="loc"/> 最近的节点（截断距离严格更小才换，先本节点后各子树）。</summary>
    public LightningNode ClosestNode(Point2 loc)
    {
        LightningNode best = this;
        long bestDist = LightningSupport.Norm(P.X - loc.X, P.Y - loc.Y);
        foreach (LightningNode c in Children)
        {
            LightningNode cand = c.ClosestNode(loc);
            long d = LightningSupport.Norm(cand.P.X - loc.X, cand.P.Y - loc.Y);
            if (d < bestDist)
            {
                bestDist = d;
                best = cand;
            }
        }

        return best;
    }

    /// <summary>
    /// 对齐到下层轮廓：本节点在轮廓内（在边上算内）时保留，各子节点递归后，子→本段被判穿出轮廓的子树断开成新根（清落地点），
    /// 本节点也清落地点；本节点在轮廓外时它与不保留的子树一并舍去，保留的子树以本节点位置为落地点成为新根。返回本节点是否保留。
    /// </summary>
    private bool Realign(IReadOnlyList<Point2[]> outlines, LightningGrid grid, List<LightningNode> rerooted, in LightningCrossing crossing)
    {
        if (outlines.Count == 0)
        {
            return false;
        }

        if (Inside(outlines, P))
        {
            bool reground = false;
            var kept = new List<LightningNode>(Children.Count);
            foreach (LightningNode child in Children)
            {
                bool connect = child.Realign(outlines, grid, rerooted, crossing);
                if (connect && crossing.Cuts(grid, child.P, P))
                {
                    child.LastGround = null;
                    child.Parent = null;
                    child.IsRoot = true;
                    rerooted.Add(child);
                    reground = true;
                    connect = false;
                }

                if (connect)
                {
                    kept.Add(child);
                }
            }

            Children.Clear();
            Children.AddRange(kept);
            if (reground)
            {
                LastGround = null;
            }

            return true;
        }

        foreach (LightningNode child in Children)
        {
            if (child.Realign(outlines, grid, rerooted, crossing))
            {
                child.LastGround = P;
                child.Parent = null;
                child.IsRoot = true;
                rerooted.Add(child);
            }
        }

        Children.Clear();
        return false;
    }

    /// <summary>点在多边形组内：任一环上（边界）即算内，否则按各环"在内"计数的奇偶（ClipperLib PointInPolygon）。</summary>
    internal static bool Inside(IReadOnlyList<Point2[]> polygons, Point2 p)
    {
        int count = 0;
        foreach (Point2[] ring in polygons)
        {
            int r = PointInRing(p, ring);
            if (r == -1)
            {
                return true;
            }

            count += r;
        }

        return (count % 2) == 1;
    }

    /// <summary>点与环：1 内、0 外、−1 在边上（交叉数法，整数运算；原版 Clipper 的 PointInPolygon 定义）。</summary>
    private static int PointInRing(Point2 pt, Point2[] ring)
    {
        int result = 0;
        int n = ring.Length;
        if (n < 3)
        {
            return 0;
        }

        Point2 ip = ring[0];
        for (int i = 1; i <= n; i++)
        {
            Point2 np = i == n ? ring[0] : ring[i];
            if (np.Y == pt.Y && (np.X == pt.X || (ip.Y == pt.Y && ((np.X > pt.X) == (ip.X < pt.X)))))
            {
                return -1;
            }

            if ((ip.Y < pt.Y) != (np.Y < pt.Y))
            {
                if (ip.X >= pt.X)
                {
                    if (np.X > pt.X)
                    {
                        result = 1 - result;
                    }
                    else
                    {
                        Int128 d = ((Int128)(ip.X - pt.X) * (np.Y - pt.Y)) - ((Int128)(np.X - pt.X) * (ip.Y - pt.Y));
                        if (d == 0)
                        {
                            return -1;
                        }

                        if ((d > 0) == (np.Y > ip.Y))
                        {
                            result = 1 - result;
                        }
                    }
                }
                else if (np.X > pt.X)
                {
                    Int128 d = ((Int128)(ip.X - pt.X) * (np.Y - pt.Y)) - ((Int128)(np.X - pt.X) * (ip.Y - pt.Y));
                    if (d == 0)
                    {
                        return -1;
                    }

                    if ((d > 0) == (np.Y > ip.Y))
                    {
                        result = 1 - result;
                    }
                }
            }

            ip = np;
        }

        return result;
    }

    private readonly record struct Junction(long TotalDist, Point2 Loc);

    /// <summary>拉直：单子链上的节点向"上一个分叉点→下一个分叉点"的连线移动（每次 ≤ magnitude），近共线的中间点去掉；分叉点按各方向的加权单位向量移动（≤ 3/4 magnitude）。</summary>
    private void Straighten(long magnitude, long maxColinear) => Straighten(magnitude, P, 0, maxColinear * maxColinear);

    private Junction Straighten(long magnitude, Point2 above, long accumulated, long maxColinear2)
    {
        long junctionMagnitude = magnitude * 3 / 4;
        if (Children.Count == 1)
        {
            LightningNode child = Children[0];
            long childDist = LightningSupport.Norm(P.X - child.P.X, P.Y - child.P.Y);
            Junction below = child.Straighten(magnitude, above, accumulated + childDist, maxColinear2);
            Point2 a = above, b = below.Loc;
            if (a != b)
            {
                long abx = b.X - a.X, aby = b.Y - a.Y;
                long div = Math.Max(1L, below.TotalDist);
                var dest = new Point2(a.X + (abx * accumulated / div), a.Y + (aby * accumulated / div));
                long dx = dest.X - P.X, dy = dest.Y - P.Y;
                if ((dx * dx) + (dy * dy) <= magnitude * magnitude)
                {
                    P = dest;
                }
                else
                {
                    Point2 step = LightningSupport.Scaled(dx, dy, magnitude);
                    P = new Point2(P.X + step.X, P.Y + step.Y);
                }
            }

            // 去掉直线段上的中间点（子节点可能已被递归去掉，重新取）。
            child = Children[0];
            LightningNode? parent = Parent;
            if (parent is not null)
            {
                long cx = child.P.X - parent.P.X, cy = child.P.Y - parent.P.Y;
                if ((cx * cx) + (cy * cy) < maxColinear2 && LightningSupport.LineDistance2(P, parent.P, child.P) < 10 * 10)
                {
                    child.Parent = parent;
                    int at = parent.Children.FindIndex(s => ReferenceEquals(s, this));
                    if (at >= 0)
                    {
                        parent.Children[at] = child;
                    }
                }
            }

            return below;
        }

        const double Weight = 1000;
        Point2 dir = LightningSupport.Scaled(above.X - P.X, above.Y - P.Y, Weight);
        long mx = dir.X, my = dir.Y;
        bool prevent = false;
        for (int i = 0; i < Children.Count; i++)
        {
            // 下标循环：子节点的拉直可能把它自己在本表中的位置换成它的子节点（去共线点）。
            LightningNode child = Children[i];
            long childDist = LightningSupport.Norm(P.X - child.P.X, P.Y - child.P.Y);
            Junction below = child.Straighten(magnitude, P, childDist, maxColinear2);
            Point2 d = LightningSupport.Scaled(below.Loc.X - P.X, below.Loc.Y - P.Y, Weight);
            mx += d.X;
            my += d.Y;
            if (below.TotalDist < magnitude)
            {
                prevent = true; // 防止拉直与分叉点移动来回打架
            }
        }

        if ((mx != 0 || my != 0) && Children.Count > 0 && !IsRoot && !prevent)
        {
            long len = (long)Math.Sqrt(((double)mx * mx) + ((double)my * my));
            if (len > junctionMagnitude)
            {
                mx = mx * junctionMagnitude / len;
                my = my * junctionMagnitude / len;
            }

            P = new Point2(P.X + mx, P.Y + my);
        }

        return new Junction(accumulated, P);
    }

    /// <summary>从叶端修剪 <paramref name="distance"/>：整段都在修剪长度内的叶段删去，修剪止于段中时把子节点挪到止点；返回已修剪的最大长度。</summary>
    private long Prune(long distance)
    {
        if (distance <= 0)
        {
            return 0;
        }

        long maxPruned = 0;
        for (int i = 0; i < Children.Count;)
        {
            LightningNode child = Children[i];
            long pruned = child.Prune(distance);
            if (pruned >= distance)
            {
                maxPruned = Math.Max(maxPruned, pruned);
                i++;
                continue;
            }

            Point2 a = P, b = child.P;
            long bax = a.X - b.X, bay = a.Y - b.Y;
            long len = LightningSupport.Norm(bax, bay);
            if (pruned + len <= distance)
            {
                maxPruned = Math.Max(maxPruned, pruned + len);
                Children.RemoveAt(i);
            }
            else
            {
                Point2 step = LightningSupport.Scaled(bax, bay, distance - pruned);
                child.P = new Point2(b.X + step.X, b.Y + step.Y);
                maxPruned = Math.Max(maxPruned, distance);
                i++;
            }
        }

        return maxPruned;
    }

    /// <summary>
    /// 转成折线：随机数按根位置的点哈希播种（MT19937-64），每个分叉点取 rng() mod 子数 为延续的子节点，其余子节点各起一条线；
    /// 线从叶走向分叉点。之后每条线的分叉端收回 <paramref name="overlap"/>，剩不到两点的线删去（以末条线补位）。
    /// </summary>
    public void ConvertToPolylines(List<List<Point2>> output, long overlap)
    {
        var result = new List<List<Point2>> { new() };
        var rng = new MersenneTwister64(LightningSupport.Hash(P));
        ConvertToPolylines(0, result, rng);
        RemoveJunctionOverlap(result, overlap);
        output.AddRange(result);
    }

    private void ConvertToPolylines(int line, List<List<Point2>> output, MersenneTwister64 rng)
    {
        if (Children.Count == 0)
        {
            output[line].Add(P);
            return;
        }

        int count = Children.Count;
        int first = (int)(rng.Next() % (ulong)count);
        Children[first].ConvertToPolylines(line, output, rng);
        output[line].Add(P);
        for (int k = 1; k < count; k++)
        {
            LightningNode child = Children[(first + k) % count];
            output.Add([]);
            int childLine = output.Count - 1;
            child.ConvertToPolylines(childLine, output, rng);
            output[childLine].Add(P);
        }
    }

    private static void RemoveJunctionOverlap(List<List<Point2>> lines, long overlap)
    {
        int i = 0;
        while (i < lines.Count)
        {
            List<Point2> pl = lines[i];
            if (pl.Count <= 1)
            {
                lines[i] = lines[^1];
                lines.RemoveAt(lines.Count - 1);
                continue;
            }

            long remaining = overlap;
            Point2 a = pl[^1];
            for (int k = pl.Count - 2; k >= 0; k--)
            {
                Point2 b = pl[k];
                long abx = b.X - a.X, aby = b.Y - a.Y;
                long len = LightningSupport.Norm(abx, aby);
                if (len >= remaining)
                {
                    double f = len == 0 ? 0 : (double)remaining / len;
                    pl[^1] = new Point2(a.X + (long)(abx * f), a.Y + (long)(aby * f));
                    break;
                }

                remaining -= len;
                pl.RemoveAt(pl.Count - 1);
                a = b;
            }

            if (pl.Count <= 1)
            {
                lines[i] = lines[^1];
                lines.RemoveAt(lines.Count - 1);
            }
            else
            {
                i++;
            }
        }
    }
}
