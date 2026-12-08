using System;
using System.Collections.Generic;
using System.Threading;

namespace SlicerNet.Core.Paint;

/// <summary>一个涂色区域对一个三角形的覆盖：不碰、跨过边界（要细分）、整个盖住。</summary>
internal enum RegionCoverage
{
    None,
    Partial,
    Full,
}

/// <summary>按区域涂一种状态的结果：新建节点数、涂到的原始面数、节点预算是否用尽、是否取消。</summary>
internal struct RegionPaintResult
{
    internal long NodesCreated;
    internal int FacetsTouched;
    internal bool BudgetExhausted;
    internal bool Canceled;
}

/// <summary>按区域涂色〔照 Bambu Studio 2.9.2.62 TriangleSelector::paint_region / paint_region_recursive〕。</summary>
internal sealed partial class TriangleSelector
{
    // 每走这么多个节点查一次取消（原版 RegionPaintCancelPollInterval）。
    private const int RegionPaintCancelPollInterval = 256;

    /// <summary>
    /// 像一笔真实的刷子那样把一个源区域涂到本网格上：区域整个盖住的三角形整片涂，部分盖住的细分，细分到边长下限 <paramref name="edgeLimit"/>
    /// （网格本地长度）为止；到下限仍有接触的涂上（保守：比叶还细的特征不会被抹掉，最多外扩一片叶）。依次涂几个区域与用户依次下几笔相同，嵌套按涂的次序决定。
    /// 从 <paramref name="startFacets"/> 起广度优先走原始面，涂到的面再走它的邻面。装上的边长下限返回前复原。
    /// </summary>
    internal RegionPaintResult PaintRegion(
        IReadOnlyList<int> startFacets,
        Func<Vec3f, Vec3f, Vec3f, RegionCoverage> coverage,
        EnforcerBlockerType newState,
        float edgeLimit,
        long nodeBudget,
        int maxDepth,
        CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(startFacets);
        ArgumentNullException.ThrowIfNull(coverage);
        var ctx = new RegionContext(coverage, newState, maxDepth, nodeBudget, cancel);
        if (_origSizeIndices == 0)
        {
            return ctx.Result;
        }

        float savedEdgeLimitSqr = _edgeLimitSqr;
        try
        {
            SetEdgeLimit(edgeLimit);
            var visited = new bool[_origSizeIndices];
            var facetsToCheck = new List<int>(startFacets.Count + 16);
            foreach (int facet in startFacets)
            {
                if (facet >= 0 && facet < _origSizeIndices)
                {
                    facetsToCheck.Add(facet);
                }
            }

            for (int head = 0; head < facetsToCheck.Count; ++head)
            {
                int facet = facetsToCheck[head];
                if (visited[facet])
                {
                    continue;
                }

                visited[facet] = true;
                if (RegionPaintCanceled(ctx))
                {
                    return ctx.Result;
                }

                if (!_triangles[facet].Valid)
                {
                    continue;
                }

                bool painted = PaintRegionRecursive(facet, _neighbors[facet], 0, ctx);
                if (ctx.Result.Canceled)
                {
                    return ctx.Result;
                }

                if (!painted)
                {
                    continue;
                }

                ++ctx.Result.FacetsTouched;

                // 同状态的子三角形并回父三角形：区域内部不管边界处细分多深都只占一个节点。
                RemoveUselessChildren(facet);
                Vec3i n = _neighbors[facet];
                for (int i = 0; i < 3; i++)
                {
                    if (n[i] >= 0 && n[i] < _origSizeIndices && !visited[n[i]])
                    {
                        facetsToCheck.Add(n[i]);
                    }
                }

                if (ctx.Result.BudgetExhausted)
                {
                    break;
                }
            }

            if (2 * _invalidTriangles > _triangleCount)
            {
                GarbageCollect();
            }

            return ctx.Result;
        }
        finally
        {
            _edgeLimitSqr = savedEdgeLimitSqr;
        }
    }

    /// <summary>原始三角形 <paramref name="root"/> 的每片有效叶（三个顶点、状态），深度优先、子三角形按次序。</summary>
    internal void ForEachLeaf(int root, Action<Vec3f, Vec3f, Vec3f, EnforcerBlockerType> visit)
    {
        ArgumentNullException.ThrowIfNull(visit);
        if (root < 0 || root >= _triangleCount)
        {
            return;
        }

        var stack = new Stack<int>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            int t = stack.Pop();
            ref readonly Triangle tr = ref _triangles[t];
            if (!tr.Valid)
            {
                continue;
            }

            if (tr.IsSplit)
            {
                for (int i = tr.NumberOfSplits; i >= 0; i--)
                {
                    stack.Push(tr.Child(i));
                }

                continue;
            }

            visit(_vertices[tr.V0].V, _vertices[tr.V1].V, _vertices[tr.V2].V, tr.State);
        }
    }

    private static bool RegionPaintCanceled(RegionContext ctx)
    {
        if (++ctx.StepsSinceCancelCheck < RegionPaintCancelPollInterval)
        {
            return false;
        }

        ctx.StepsSinceCancelCheck = 0;
        if (!ctx.Cancel.IsCancellationRequested)
        {
            return false;
        }

        ctx.Result.Canceled = true;
        return true;
    }

    private bool PaintRegionRecursive(int facetIdx, Vec3i neighbors, int depth, RegionContext ctx)
    {
        if (!_triangles[facetIdx].Valid || RegionPaintCanceled(ctx))
        {
            return false;
        }

        RegionCoverage c = ctx.Coverage(_vertices[_triangles[facetIdx].V0].V, _vertices[_triangles[facetIdx].V1].V, _vertices[_triangles[facetIdx].V2].V);
        if (c == RegionCoverage.None)
        {
            return false;
        }

        if (c == RegionCoverage.Full)
        {
            // 整个在区域里：丢掉细分，整片涂。
            UndivideTriangle(facetIdx);
            _triangles[facetIdx].State = ctx.NewState;
            return true;
        }

        // 区域边界跨过本三角形：细分后递归；SplitTriangle 不分已到边长下限的边，递归由此终止。
        if (!_triangles[facetIdx].IsSplit)
        {
            bool budgetLeft = ctx.Result.NodesCreated + 4 <= ctx.NodeBudget;
            if (!budgetLeft)
            {
                ctx.Result.BudgetExhausted = true;
            }

            if (depth >= ctx.MaxDepth || !budgetLeft)
            {
                // 不能再细分时接触即涂（保守）。
                _triangles[facetIdx].State = ctx.NewState;
                return true;
            }

            SplitTriangle(facetIdx, neighbors);
            if (!_triangles[facetIdx].IsSplit)
            {
                // 各边都已到边长下限。
                _triangles[facetIdx].State = ctx.NewState;
                return true;
            }

            ctx.Result.NodesCreated += _triangles[facetIdx].NumberOfSplits + 1;
        }

        int children = _triangles[facetIdx].NumberOfSplits + 1;
        for (int i = 0; i < children; ++i)
        {
            // 每次重取：递归可能使数组重新分配。
            int child = _triangles[facetIdx].Child(i);
            Vec3i cn = ChildNeighbors(in _triangles[facetIdx], neighbors, i);
            PaintRegionRecursive(child, cn, depth + 1, ctx);
            if (ctx.Result.Canceled)
            {
                return true;
            }
        }

        return true;
    }

    /// <summary>一次按区域涂色从上到下带着的东西（原版 RegionPaintContext）。</summary>
    private sealed class RegionContext(Func<Vec3f, Vec3f, Vec3f, RegionCoverage> coverage, EnforcerBlockerType newState, int maxDepth, long nodeBudget,
        CancellationToken cancel)
    {
        internal Func<Vec3f, Vec3f, Vec3f, RegionCoverage> Coverage { get; } = coverage;

        internal EnforcerBlockerType NewState { get; } = newState;

        internal int MaxDepth { get; } = maxDepth;

        internal long NodeBudget { get; } = nodeBudget;

        internal CancellationToken Cancel { get; } = cancel;

        internal int StepsSinceCancelCheck;

        internal RegionPaintResult Result;
    }
}
