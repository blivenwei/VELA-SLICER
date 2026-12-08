using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Geo.Ordering;

/// <summary>闭合环的一个入口候选：顶点位置（从 0 开始）与非负入口罚项。</summary>
public readonly record struct EntryCandidate(int VertexIndex, long Penalty);

/// <summary>一条待排序的路径。序号非负、调用内唯一；分组优先级升序访问。闭合环的入口候选集缺省为全部顶点、罚项 0；开放路径的入口罚项按方向给出。</summary>
public sealed class OrderPath
{
    public OrderPath(
        int id,
        int priority,
        Point2[] vertices,
        bool isClosed,
        bool allowReverse = true,
        IReadOnlyList<EntryCandidate>? entries = null,
        long forwardPenalty = 0,
        long reversePenalty = 0)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        Id = id;
        Priority = priority;
        Vertices = vertices;
        IsClosed = isClosed;
        AllowReverse = allowReverse;
        Entries = entries;
        ForwardPenalty = forwardPenalty;
        ReversePenalty = reversePenalty;
    }

    public int Id { get; }

    public int Priority { get; }

    public Point2[] Vertices { get; }

    public bool IsClosed { get; }

    /// <summary>开放路径是否允许反向（闭合环忽略）。</summary>
    public bool AllowReverse { get; }

    /// <summary>闭合环的入口候选集；null 表示全部顶点、罚项 0（开放路径忽略）。</summary>
    public IReadOnlyList<EntryCandidate>? Entries { get; }

    /// <summary>开放路径正向（候选 0）的入口罚项。</summary>
    public long ForwardPenalty { get; }

    /// <summary>开放路径反向（候选 1）的入口罚项。</summary>
    public long ReversePenalty { get; }
}

/// <summary>转移罚项的一端：坐标、路径序号、候选序号。起点 P0 的路径序号与候选序号均为 −1。作为"出口"时，候选序号是该路径本次访问所用的候选。</summary>
public readonly record struct PathEndpoint(Point2 Point, int PathId, int Candidate)
{
    public bool IsStart => PathId < 0;
}

/// <summary>转移罚项 T：只能依赖两端与排序开始前已确定的数据，不得读排序过程中的状态；取值为 [0, 2^40] 内的整数。实现为值类型。</summary>
public interface ITravelPenalty
{
    public long Penalty(in PathEndpoint departure, in PathEndpoint arrival);

    /// <summary>
    /// 反向不变：把相邻两次访问 A → B 整体反向为 B̄ → Ā（路径次序互换、各自换方向，开放路径候选 j ↔ 1 − j，环不变）时，T 不变。
    /// 只用于选择 2-opt Δ 的快速算法，不改变结果；声明错误时 Release 构建由兜底输出基线 B 保证结果不劣于基线，
    /// Debug 构建会因"2-opt delta disagrees with recomputation"断言失败而终止。
    /// </summary>
    public bool IsReversalInvariant { get; }
}

/// <summary>默认转移罚项 T ≡ 0。</summary>
public readonly struct NoTravelPenalty : ITravelPenalty
{
    public long Penalty(in PathEndpoint departure, in PathEndpoint arrival) => 0;

    public bool IsReversalInvariant => true;
}

/// <summary>访问序列的一项：路径序号、是否反向（开放路径）、候选序号、入口顶点位置。</summary>
public readonly record struct OrderStep(int PathId, bool Reversed, int Candidate, int EntryVertex);

/// <summary>排序结果。</summary>
public sealed class OrderResult
{
    internal OrderResult(OrderStep[] steps, long totalCost, OrderStep[] baseline, long baselineCost, int acceptedMoves, bool fallbackUsed)
    {
        Steps = steps;
        TotalCost = totalCost;
        BaselineSteps = baseline;
        BaselineCost = baselineCost;
        AcceptedMoves = acceptedMoves;
        FallbackUsed = fallbackUsed;
    }

    /// <summary>访问序列。</summary>
    public IReadOnlyList<OrderStep> Steps { get; }

    /// <summary>序列总代价（精确整数）。</summary>
    public long TotalCost { get; }

    /// <summary>贪心基线 B 的序列（诊断）。</summary>
    public IReadOnlyList<OrderStep> BaselineSteps { get; }

    /// <summary>B 的总代价。</summary>
    public long BaselineCost { get; }

    /// <summary>接受的局部改进移动数（诊断）。</summary>
    public int AcceptedMoves { get; }

    /// <summary>局部改进中求值的移动数（诊断）。</summary>
    public long AttemptedMoves { get; internal init; }

    /// <summary>兜底是否触发（正确实现恒为 false）。</summary>
    public bool FallbackUsed { get; }
}
