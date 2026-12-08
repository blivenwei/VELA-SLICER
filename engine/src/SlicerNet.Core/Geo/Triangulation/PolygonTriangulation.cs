using System;
using System.Threading;
using SlicerNet.Core.Geo.Scan;

namespace SlicerNet.Core.Geo.Triangulation;

/// <summary>
/// 带孔多边形三角剖分。单调分解 + 单调片线性三角化，
/// 整数精确，不产生新顶点；前提一律校验，违例时返回错误、不输出。
/// </summary>
public static class PolygonTriangulation
{
    public const int MaxVertices = 1 << 26;

    internal const int FastPathMaxVertices = 16;

    /// <summary>
    /// 输出缓冲的上界 T_max = n + 2h − 2（n 为顶点总数，h = 环数 − 1）；0 个环时为 0，结果小于 0 时为 0。
    /// 以 long 计算：环长含负数，或结果超出 int 时抛 <see cref="ArgumentException"/>。
    /// 通过 T0 的输入各环 ≥ 3 个顶点，h ≤ n / 3，T_max ≤ 5n/3 &lt; 2^27，不会溢出。
    /// </summary>
    public static int MaxTriangleCount(ReadOnlySpan<int> ringLengths)
    {
        if (ringLengths.Length == 0)
        {
            return 0;
        }

        long n = 0;
        foreach (int l in ringLengths)
        {
            if (l < 0)
            {
                throw new ArgumentException("ring lengths must be non-negative", nameof(ringLengths));
            }

            n += l;
        }

        long t = n + (2L * (ringLengths.Length - 1)) - 2;
        if (t > int.MaxValue)
        {
            throw new ArgumentException("triangle count bound exceeds int range", nameof(ringLengths));
        }

        return (int)Math.Max(0, t);
    }

    /// <summary>
    /// 主入口。vertices 为按调用方顺序首尾相接的各环（环 0 为外环，其余为孔；首尾不重复存储），
    /// ringLengths[r] 为环 r 的顶点数。output 长度须不小于 <see cref="MaxTriangleCount"/>。工作区取本线程缓存。
    /// </summary>
    public static TriangulationResult Triangulate(
        ReadOnlySpan<Point2> vertices,
        ReadOnlySpan<int> ringLengths,
        Span<Triangle> output,
        CancellationToken cancellationToken = default)
    {
        int n = Validate(vertices, ringLengths, output, out TriangulationResult early);
        if (n < 0)
        {
            return early;
        }

        TriangulationWorkspace ws = TriangulationWorkspace.Take(n);
        try
        {
            return Core(vertices, ringLengths, output, ws, allowFastPath: true, cancellationToken);
        }
        finally
        {
            TriangulationWorkspace.Give(ws);
        }
    }

    /// <summary>同上，工作区由调用方持有。行为与主入口逐字节相同。</summary>
    public static TriangulationResult Triangulate(
        ReadOnlySpan<Point2> vertices,
        ReadOnlySpan<int> ringLengths,
        Span<Triangle> output,
        TriangulationWorkspace workspace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        int n = Validate(vertices, ringLengths, output, out TriangulationResult early);
        if (n < 0)
        {
            return early;
        }

        return Core(vertices, ringLengths, output, workspace, allowFastPath: true, cancellationToken);
    }

    /// <summary>测试入口：可强制走通用路径（差分测试）。</summary>
    internal static TriangulationResult TriangulateInternal(
        ReadOnlySpan<Point2> vertices,
        ReadOnlySpan<int> ringLengths,
        Span<Triangle> output,
        TriangulationWorkspace workspace,
        bool allowFastPath)
    {
        int n = Validate(vertices, ringLengths, output, out TriangulationResult early);
        if (n < 0)
        {
            return early;
        }

        return Core(vertices, ringLengths, output, workspace, allowFastPath, CancellationToken.None);
    }

    /// <summary>
    /// 入口检查。次序：环长负数（参数异常）→ Σ 环长（long）&gt; 2^26（TRI-01 资源上限，不带位置）→ 空输入成功 →
    /// vertices.Length ≠ Σ（参数异常）。输出缓冲长度在 T0 通过之后检查（TriangulationCore），所以"环太短"之类以 TRI-01 返回。
    /// 返回顶点总数；返回 −1 时 early 为最终结果。
    /// </summary>
    private static int Validate(ReadOnlySpan<Point2> vertices, ReadOnlySpan<int> ringLengths, Span<Triangle> output, out TriangulationResult early)
    {
        early = default;
        long sum = 0;
        foreach (int l in ringLengths)
        {
            if (l < 0)
            {
                throw new ArgumentException("ring lengths must be non-negative", nameof(ringLengths));
            }

            sum += l;
        }

        if (sum > MaxVertices)
        {
            early = TriangulationResult.Fail(new TriangulationError(GeoErrorCode.Tri01, TriDetail.Tri01ResourceLimit, default, default) { IsResourceLimit = true });
            return -1;
        }

        if (ringLengths.Length == 0)
        {
            early = TriangulationResult.Success(0);
            return -1;
        }

        if (vertices.Length != sum)
        {
            throw new ArgumentException("vertices.Length must equal the sum of ring lengths", nameof(vertices));
        }

        _ = output;
        return (int)sum;
    }

    private static TriangulationResult Core(
        ReadOnlySpan<Point2> vertices,
        ReadOnlySpan<int> ringLengths,
        Span<Triangle> output,
        TriangulationWorkspace ws,
        bool allowFastPath,
        CancellationToken ct)
    {
        int r = ringLengths.Length;
        ws.EnsureSelection(r);
        Span<int> offsets = ws.CallerOffsets.AsSpan(0, r);
        Span<int> rings = ws.Selection.AsSpan(0, r);
        int acc = 0;
        for (int i = 0; i < r; i++)
        {
            offsets[i] = acc;
            acc += ringLengths[i];
            rings[i] = i;
        }

        bool fast = allowFastPath && r == 1 && acc <= FastPathMaxVertices;
        return fast
            ? TriangulationCore.Run<LinearStatus>(vertices, offsets, ringLengths, rings, ws, output, CoreMode.Full, ct)
            : TriangulationCore.Run<AvlStatus>(vertices, offsets, ringLengths, rings, ws, output, CoreMode.Full, ct);
    }
}
