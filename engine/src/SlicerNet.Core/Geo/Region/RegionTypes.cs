using System;
using System.Collections.Generic;
using System.Threading;

namespace SlicerNet.Core.Geo;

/// <summary>双组布尔运算。差集为"主体 − 裁剪体"。</summary>
public enum BooleanOp
{
    Union = 0,
    Intersection = 1,
    Difference = 2,
    Xor = 3,
}

/// <summary>偏置的连接方式。不暴露 bevel。</summary>
public enum JoinKind
{
    Miter = 0,
    Square = 1,
    Round = 2,
}

/// <summary>开放折线偏置的端点方式；<see cref="Joined"/> 为"首尾相连后按闭合多边形处理"。</summary>
public enum EndKind
{
    Butt = 0,
    Square = 1,
    Round = 2,
    Joined = 3,
}

/// <summary>开放折线偏置的圆弧逼近方向：调用方必须按自己的安全方向显式给出。<see cref="Inscribed"/>：结果 ⊆ 真 折线 ⊕ δ（偏小，例如悬臂 L 缓冲）；<see cref="Circumscribed"/>：结果 ⊇ 真 折线
/// ⊕ δ（偏大，例如 P7c 占位）。</summary>
public enum ArcSide
{
    Unspecified = 0,
    Inscribed = 1,
    Circumscribed = 2,
}

/// <summary>开放折线裁剪保留哪一侧。</summary>
public enum ClipKeep
{
    Inside = 0,
    Outside = 1,
}

/// <summary>闭合区域运算的参数。长度单位 nm，面积单位 nm²，全部为整数。面积过滤与简化只作用于最终输出；管线内部的中间规范化一律按 0 处理。</summary>
public readonly record struct RegionOptions
{
    /// <summary>规格给定的简化容差默认值 2 nm。下游规格必须显式传入该值；本类型的缺省（<c>default</c> 或未设置）为 0（关闭），不依赖接口缺省。</summary>
    public const long DefaultSimplifyTolerance = 2;

    /// <summary>外轮廓（偶数深度）的最小面积，|面积| 小于它的节点连同子树删除。默认 0。</summary>
    public long MinArea { get; init; }

    /// <summary>孔（奇数深度）的最小面积；空则等于 <see cref="MinArea"/>。</summary>
    public long? MinHoleArea { get; init; }

    /// <summary>结果清理的简化容差（nm，[0, 1000]；未设置为 0 = 关闭，规格默认值见 <see cref="DefaultSimplifyTolerance"/>）。</summary>
    public long SimplifyTolerance { get; init; }

    /// <summary>调用方声明输入已规范化，可跳过输入规范化与偏置前的并集。</summary>
    public bool AssumeCanonical { get; init; }

    /// <summary>取消。在步骤之间与长循环中检查；库调用本身不可取消。</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>复用的工作区。为空时入口临时创建一个，结果相同、只是更慢。</summary>
    public GeoWorkspace? Workspace { get; init; }

    internal long EffectiveMinHoleArea => MinHoleArea ?? MinArea;

    /// <summary>管线内部的中间规范化（偏置前并集、不同填充规则的预并集、裁剪体规范化）：不过滤、不简化。</summary>
    internal RegionOptions Intermediate() => this with { MinArea = 0, MinHoleArea = 0, SimplifyTolerance = 0, AssumeCanonical = false };
}

/// <summary>偏置参数：<see cref="RegionOptions"/> 加连接方式、miter 限制与圆弧容差。</summary>
public readonly record struct OffsetOptions
{
    public OffsetOptions()
    {
    }

    public RegionOptions Region { get; init; }

    public JoinKind Join { get; init; } = JoinKind.Miter;

    /// <summary>miter 限制，[1, 10]，默认 2。天然浮点参数，只校验后原样传给库。</summary>
    public double MiterLimit { get; init; } = 2.0;

    /// <summary>圆弧离散容差（nm，≥ 1，默认 1000）。</summary>
    public long ArcTolerance { get; init; } = 1000;

    public ArcSide ArcSide { get; init; }
}

/// <summary>闭合环输入：二选一包装规范集合或任意闭合环。不做隐式转换。</summary>
public readonly struct RingInput
{
    private RingInput(PolygonSet? set, IReadOnlyList<Point2[]>? rings)
    {
        Set = set;
        Rings = rings;
    }

    internal PolygonSet? Set { get; }

    internal IReadOnlyList<Point2[]>? Rings { get; }

    /// <summary>已有的规范集合（可走幂等快速通道）。</summary>
    public static RingInput FromSet(PolygonSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        return new RingInput(set, null);
    }

    /// <summary>任意闭合环：允许自相交、重合边、共线点、方向错误、零面积环。</summary>
    public static RingInput FromRings(IReadOnlyList<Point2[]> rings)
    {
        ArgumentNullException.ThrowIfNull(rings);
        return new RingInput(null, rings);
    }

    internal bool IsDefault => Set is null && Rings is null;
}

/// <summary>开放折线输入。</summary>
public readonly struct PolylineInput
{
    private PolylineInput(IReadOnlyList<Point2[]>? lines, PolylineSet? set)
    {
        Lines = lines;
        Set = set;
    }

    internal IReadOnlyList<Point2[]>? Lines { get; }

    internal PolylineSet? Set { get; }

    public static PolylineInput FromLines(IReadOnlyList<Point2[]> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        return new PolylineInput(lines, null);
    }

    public static PolylineInput FromSet(PolylineSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        return new PolylineInput(null, set);
    }

    internal int Count => Set?.Count ?? Lines?.Count ?? 0;

    internal ReadOnlySpan<Point2> Line(int i) => Set is not null ? Set[i] : Lines![i];
}

/// <summary>开放折线集合（不可变）：每条 ≥ 2 个顶点、无零长度段，方向与顺序同输入。</summary>
public sealed class PolylineSet
{
    private readonly Point2[][] _lines;

    internal PolylineSet(Point2[][] lines) => _lines = lines;

    public static PolylineSet Empty { get; } = new([]);

    public int Count => _lines.Length;

    public ReadOnlySpan<Point2> this[int index] => _lines[index];
}
