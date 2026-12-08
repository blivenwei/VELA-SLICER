using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Geo.Simplification;

/// <summary>简化的元素：闭合环（规范形式、严格简单）或开放折线（≥ 2 个顶点，有方向）。</summary>
public readonly record struct SimplifyElement(Point2[] Vertices, bool IsClosed)
{
    /// <summary>
    /// 调用方钉住的顶点：本元素输入顶点序列中的下标，任意次序。
    /// 钉住顶点永不删除、不移动，可以与新邻点共线；不参与任何拓扑判断。默认（空）与不提供逐字节等同。
    /// 下标越界或重复报 <c>E-GEO-INPUT</c>。
    /// </summary>
    public ReadOnlyMemory<int> Pinned { get; init; }

    public static SimplifyElement Ring(Point2[] vertices, ReadOnlyMemory<int> pinned = default) => new(vertices, true) { Pinned = pinned };

    public static SimplifyElement Polyline(Point2[] vertices, ReadOnlyMemory<int> pinned = default) => new(vertices, false) { Pinned = pinned };
}

/// <summary>约束几何：只参与拓扑检查，不被简化（规范形式的多边形环集合 + 开放折线集合）。</summary>
public sealed class SimplifyConstraints
{
    public SimplifyConstraints(IReadOnlyList<Point2[]>? rings, IReadOnlyList<Point2[]>? polylines)
    {
        Rings = rings ?? [];
        Polylines = polylines ?? [];
    }

    public IReadOnlyList<Point2[]> Rings { get; }

    public IReadOnlyList<Point2[]> Polylines { get; }
}

public enum SimplifyStatus
{
    /// <summary>没有删除任何顶点。</summary>
    Unchanged = 0,

    /// <summary>删除了顶点。</summary>
    Simplified = 1,

    /// <summary>参与冲突，整体恢复为输入原样。</summary>
    Restored = 2,
}

public sealed class SimplifyResult
{
    internal SimplifyResult(Point2[][] elements, SimplifyStatus[] status, int rounds, int guardOnlyBlocks)
    {
        Elements = elements;
        Status = status;
        Rounds = rounds;
        GuardOnlyBlocks = guardOnlyBlocks;
    }

    /// <summary>第 i 个输出对应第 i 个输入；顶点是输入顶点的子序列，环起点为字典序最小顶点。</summary>
    public IReadOnlyList<Point2[]> Elements { get; }

    public IReadOnlyList<SimplifyStatus> Status { get; }

    /// <summary>全层检查的轮数（诊断）。</summary>
    public int Rounds { get; }

    /// <summary>只被方向守卫拦下的次数（诊断；正确实现恒为 0）。</summary>
    public int GuardOnlyBlocks { get; }
}

internal sealed class SimplifyHooks
{
    /// <summary>关闭 (b) 第 4 条（本元素顶点）检查，复现旧规则。</summary>
    public bool DisableOwnVertexCheck { get; init; }

    /// <summary>关闭方向守卫。</summary>
    public bool DisableOrientationGuard { get; init; }

    /// <summary>第一轮全层检查前篡改某元素的输出（元素下标，当前输出）→ 新输出（须为输入顶点的子序列）。</summary>
    public Func<int, Point2[], Point2[]>? TamperBeforeCheck { get; init; }
}
