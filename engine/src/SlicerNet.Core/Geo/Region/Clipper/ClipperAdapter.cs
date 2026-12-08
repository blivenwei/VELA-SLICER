using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using C2 = Clipper2Lib;

namespace SlicerNet.Core.Geo.Region.Clipper;

/// <summary>复用的库实例与路径缓冲。随 <see cref="GeoWorkspace"/> 复用；每次调用先 Clear()。只有本文件夹可以出现 Clipper2Lib 的类型（架构测试 ClipperReferenceBoundaryTests）。</summary>
internal sealed class ClipperState
{
    internal readonly C2.Clipper64 Boolean = new();
    internal readonly C2.Paths64 Subject = new();
    internal readonly C2.Paths64 ClipPaths = new();
    internal readonly C2.Paths64 Solution = new();
    internal readonly C2.Paths64 OpenSolution = new();

    /// <summary>库直调后端复用的孔洞树输出与第二组路径缓冲；与本实例一同线程局部（随 GeoWorkspace，每单元独占）。</summary>
    internal readonly C2.PolyTree64 Tree = new();
    internal readonly C2.ClipperOffset Offset = new();

    internal readonly NativeBuffers Native = new();
    internal readonly C2.Paths64 Scratch = new();
    internal readonly List<Point2[]> Holes = new();
    internal readonly List<bool> HoleKept = new();
    internal readonly List<Polygon> Polygons = new();
    internal readonly List<Point2[]> Lines = new();
    private readonly List<C2.Path64> _spare = new();
    private int _used;

    internal void ResetPaths()
    {
        Subject.Clear();
        ClipPaths.Clear();
        Solution.Clear();
        OpenSolution.Clear();
        Scratch.Clear();
        _used = 0;
    }

    internal C2.Path64 NextPath(int capacity)
    {
        if (_used == _spare.Count)
        {
            _spare.Add(new C2.Path64(capacity));
        }

        C2.Path64 p = _spare[_used++];
        p.Clear();
        p.EnsureCapacity(capacity);
        return p;
    }
}

/// <summary>
/// 精确管线的 Clipper2 适配层。缺省走原生 PolyClipping（<see cref="NativeClipper"/>），显式托管时用 C# 版 Clipper2。
/// 只用 Int64 接口，不用 PolyTree64 与库的清理函数。进入库之前减去规范局部原点 O（P2），返回后加回并做输出域检查。
/// 库内的浮点只产生构造点，拓扑一律由管线的精确步骤重建。
/// </summary>
internal static class ClipperAdapter
{
    /// <summary>只供测试：令库的执行视为失败（检验"库失败 ⇒ 内部错误"）。生产恒为 false。</summary>
    internal static readonly System.Threading.AsyncLocal<bool> TestForceFailure = new();

    /// <summary>布尔运算（P3）。<paramref name="clip"/> 为空表示单组并集。两组的填充规则相同（不同时由调用方先各自并集）。</summary>
    public static void Boolean(ClipperState st, BooleanOp op, FillRule fill, RingBuffer subject, RingBuffer? clip,
        Point2 origin, bool preserveCollinear, RingBuffer output, bool offset = false)
    {
        st.ResetPaths();
        Load(st, subject, origin, st.Subject);
        if (clip is not null)
        {
            Load(st, clip, origin, st.ClipPaths);
        }

        C2.ClipType type = op switch
        {
            BooleanOp.Union => C2.ClipType.Union,
            BooleanOp.Intersection => C2.ClipType.Intersection,
            BooleanOp.Difference => C2.ClipType.Difference,
            _ => C2.ClipType.Xor,
        };
        bool ok;
        if (NativeClipper.Enabled)
        {
            // 缺省走原生 PolyClipping（平面路径输出，PreserveCollinear 照参数，ReverseSolution = false）；原生不可用时 Enabled 已报错。
            ok = NativeClipper.BooleanPaths(type, Map(fill), preserveCollinear, st.Subject, st.ClipPaths.Count > 0 ? st.ClipPaths : null, st.Solution, st.Native)
                && !TestForceFailure.Value;
        }
        else
        {
            // 显式托管（SLICERNET_GEO_NATIVE=0）。
            C2.Clipper64 c = st.Boolean;
            c.Clear();
            c.PreserveCollinear = preserveCollinear;
            c.ReverseSolution = false;
            c.AddSubject(st.Subject);
            if (st.ClipPaths.Count > 0)
            {
                c.AddClip(st.ClipPaths);
            }

            ok = c.Execute(type, Map(fill), st.Solution) && !TestForceFailure.Value;
            c.Clear();
        }

        // 库执行失败（托管：库捕获异常返回 false；原生：返回码 1 / 2）时结果为空或不完整，不得当作几何结果使用：一律按内部几何错误抛出，由调用方的现有异常路径处理。
        if (!ok)
        {
            throw new GeoException(GeoErrorCode.Internal, "boolean operation failed in the clipping library (" + op.ToString() + ")");
        }

        Unload(st.Solution, origin, output, closed: true, offset: offset);
    }

    /// <summary>圆弧容差夹取（每整圆段数 ∈ [8, 4096]）。半径 r = |d|、整圆 n 段时矢高 s(n) = r·(1 − cos(π/n)) = 2r·sin²(π/(2n))；传给库的值 t = min(max(t_user,
    /// s(4096)), s(8))。只影响段数，不产生坐标。</summary>
    public static double ClampArcTolerance(long arcTolerance, long absDelta, out bool clamped)
    {
        double r = absDelta;
        double s8 = Sagitta(r, 8);
        double s4096 = Sagitta(r, 4096);
        double t = Math.Min(Math.Max(arcTolerance, s4096), s8);
        clamped = t != arcTolerance;
        return t;
    }

    private static double Sagitta(double r, int n)
    {
        double h = Math.Sin(Math.PI / (2.0 * n));
        return 2.0 * r * h * h;
    }

    private static C2.FillRule Map(FillRule f) => f switch
    {
        FillRule.NonZero => C2.FillRule.NonZero,
        FillRule.EvenOdd => C2.FillRule.EvenOdd,
        FillRule.Positive => C2.FillRule.Positive,
        _ => C2.FillRule.Negative,
    };

    // 环缓冲 → 库路径：减去原点 O（不调用 Translation.Translate，局部坐标可能超过 2^31）。
    private static void Load(ClipperState st, RingBuffer rings, Point2 origin, C2.Paths64 target)
    {
        for (int r = 0; r < rings.RingCount; r++)
        {
            ReadOnlySpan<Point2> ring = rings.Ring(r);
            C2.Path64 path = st.NextPath(ring.Length);
            foreach (Point2 p in ring)
            {
                path.Add(new C2.Point64(p.X - origin.X, p.Y - origin.Y));
            }

            target.Add(path);
        }
    }

    // 库路径 → 环缓冲：加回原点，逐点检查允许域。越界报告库输出顺序中的第一个点。
    private static void Unload(C2.Paths64 solution, Point2 origin, RingBuffer output, bool closed, bool offset)
    {
        output.Clear();
        Span<C2.Path64> paths = CollectionsMarshal.AsSpan(solution);
        for (int r = 0; r < paths.Length; r++)
        {
            Span<C2.Point64> pts = CollectionsMarshal.AsSpan(paths[r]);
            output.BeginRing();
            for (int i = 0; i < pts.Length; i++)
            {
                var p = new Point2(pts[i].X + origin.X, pts[i].Y + origin.Y);
                if (!CoordinateDomain.Contains(p))
                {
                    output.EndRing();
                    throw new GeoException(GeoErrorCode.OutputDomain, string.Create(CultureInfo.InvariantCulture,
                        $"{GeoErrorCode.OutputDomain}: {(offset ? "offset" : "boolean")} result ring {r} vertex {i} ({p.X}, {p.Y}) outside |x|,|y| < 2^31 (S-GEO-002 3.2.8)"));
                }

                output.Add(p);
            }

            output.EndRing(closed ? 3 : 2);
        }
    }
}
