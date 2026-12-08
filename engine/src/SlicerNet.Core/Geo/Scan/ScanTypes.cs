using System;
using System.Runtime.CompilerServices;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Geo.Scan;

/// <summary>精确角序：从 +x 起逆时针；不用 atan2，不用浮点。每个乘积 &lt; 2^64，两积之差 &lt; 2^65，用 Int128。</summary>
internal static class DirectionOrder
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Half(Point2 d) => d.Y > 0 || (d.Y == 0 && d.X > 0) ? 0 : 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Compare(Point2 d1, Point2 d2)
    {
        int h1 = Half(d1);
        int h2 = Half(d2);
        if (h1 != h2)
        {
            return h1 < h2 ? -1 : 1;
        }

        Int128 l = Math.BigMul(d1.X, d2.Y);
        Int128 r = Math.BigMul(d1.Y, d2.X);
        return l > r ? -1 : l < r ? 1 : 0;
    }

    /// <summary>相对参考方向 r 的逆时针角序：r 自身最先（建面用；点积 &lt; 2^65）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CompareFrom(Point2 r, Point2 d1, Point2 d2)
    {
        int h1 = HalfFrom(r, d1);
        int h2 = HalfFrom(r, d2);
        if (h1 != h2)
        {
            return h1 < h2 ? -1 : 1;
        }

        Int128 l = Math.BigMul(d1.X, d2.Y);
        Int128 rr = Math.BigMul(d1.Y, d2.X);
        return l > rr ? -1 : l < rr ? 1 : 0;
    }

    private static int HalfFrom(Point2 r, Point2 d)
    {
        Int128 cross = Math.BigMul(r.X, d.Y) - Math.BigMul(r.Y, d.X);
        if (cross > 0)
        {
            return 0;
        }

        if (cross == 0)
        {
            Int128 dot = Math.BigMul(r.X, d.X) + Math.BigMul(r.Y, d.Y);
            return dot > 0 ? 0 : 1;
        }

        return 1;
    }
}

/// <summary>违例点：(X / D, Y / D)，分母规范为正。顶点 D = 1；交点 |N| &lt; 2^98，0 &lt; D &lt; 2^65。比较按事件序 (y, x)：顶点 vs 顶点为 long；顶点 vs 交点为 Int128；交点 vs
/// 交点为 256 位乘积比较。</summary>
internal readonly record struct ScanPoint(Int128 X, Int128 Y, Int128 D)
{
    public static ScanPoint Of(Point2 p) => new(p.X, p.Y, 1);

    public bool IsVertex => D == 1;

    public static int CompareEventOrder(ScanPoint a, ScanPoint b)
    {
        int c = Coord(a.Y, a.D, b.Y, b.D);
        return c != 0 ? c : Coord(a.X, a.D, b.X, b.D);
    }

    private static int Coord(Int128 n1, Int128 d1, Int128 n2, Int128 d2)
    {
        if (d1 == 1 && d2 == 1)
        {
            return n1.CompareTo(n2);
        }

        if (d1 == 1)
        {
            return (n1 * d2).CompareTo(n2);
        }

        if (d2 == 1)
        {
            return n1.CompareTo(n2 * d1);
        }

        return WideProduct.CompareProducts(n1, d2, n2, d1);
    }

    /// <summary>两条线段内部真交叉的交点（前置条件：ProperCross）。</summary>
    public static ScanPoint Crossing(Point2 a0, Point2 a1, Point2 b0, Point2 b1)
    {
        long dax = a1.X - a0.X;
        long day = a1.Y - a0.Y;
        long dbx = b1.X - b0.X;
        long dby = b1.Y - b0.Y;
        Int128 den = Math.BigMul(dax, dby) - Math.BigMul(day, dbx);
        Int128 num = Math.BigMul(b0.X - a0.X, dby) - Math.BigMul(b0.Y - a0.Y, dbx);
        if (den < 0)
        {
            den = -den;
            num = -num;
        }

        Int128 x = ((Int128)a0.X * den) + ((Int128)dax * num);
        Int128 y = ((Int128)a0.Y * den) + ((Int128)day * num);
        return new ScanPoint(x, y, den);
    }
}

internal enum ScanRingRole : byte
{
    Unspecified = 0,
    Outer = 1,
    Hole = 2,
}

/// <summary>扫描输入：各环依次拼接的顶点、环长、角色、分量号。</summary>
internal readonly ref struct ScanInput
{
    public ScanInput(ReadOnlySpan<Point2> vertices, ReadOnlySpan<int> ringLengths, ReadOnlySpan<ScanRingRole> roles, ReadOnlySpan<int> components)
    {
        Vertices = vertices;
        RingLengths = ringLengths;
        Roles = roles;
        Components = components;
    }

    public ReadOnlySpan<Point2> Vertices { get; }

    public ReadOnlySpan<int> RingLengths { get; }

    public ReadOnlySpan<ScanRingRole> Roles { get; }

    public ReadOnlySpan<int> Components { get; }
}

/// <summary>方向表的一项：组内某副本（全局顶点号）的入边或出边。</summary>
internal readonly record struct DirEntry(int Vertex, bool IsOut, int Edge, int Ring, Point2 Direction);

/// <summary>扇区分析的四项结论。true 表示该项成立（无违例）。</summary>
internal readonly record struct SectorFlags(bool NoSameDirection, bool Alternation, bool Laminar, bool StrictPairing)
{
    public bool AllPass => NoSameDirection && Alternation && Laminar && StrictPairing;
}

internal enum StopRule
{
    FirstDetected = 0,
    MinInEventOrder = 1,
}

/// <summary>策略（结构体泛型，静态分派，无分配）。</summary>
internal interface IScanPolicy
{
    public StopRule Stop { get; }

    public bool DeferConditional { get; }

    public bool CheckOrientation { get; }

    public bool CheckNesting { get; }

    public bool CheckWinding { get; }

    public bool SectorCriterion(ReadOnlySpan<DirEntry> entries);
}

/// <summary>重连回调看到的组。</summary>
internal readonly ref struct GroupView
{
    public GroupView(int group, Point2 point, ReadOnlySpan<int> copies, ReadOnlySpan<DirEntry> directions)
    {
        Group = group;
        Point = point;
        Copies = copies;
        Directions = directions;
    }

    public int Group { get; }

    public Point2 Point { get; }

    /// <summary>组内副本（全局顶点号，升序）。</summary>
    public ReadOnlySpan<int> Copies { get; }

    /// <summary>按角序排好的方向表（2m 项）。</summary>
    public ReadOnlySpan<DirEntry> Directions { get; }
}

/// <summary>事件后回调看到的事件：西侧紧邻边、上行块（自西向东）、下行块（自西向东）。</summary>
internal readonly ref struct EventView
{
    public EventView(int group, Point2 point, int westEdge, ReadOnlySpan<int> up, ReadOnlySpan<int> down, ReadOnlySpan<int> copies, ReadOnlySpan<DirEntry> directions)
    {
        Group = group;
        Point = point;
        WestEdge = westEdge;
        Up = up;
        Down = down;
        Copies = copies;
        Directions = directions;
    }

    public int Group { get; }

    public Point2 Point { get; }

    /// <summary>e_L：定位得到的西侧紧邻边（全局边号），没有为 −1。</summary>
    public int WestEdge { get; }

    public ReadOnlySpan<int> Up { get; }

    public ReadOnlySpan<int> Down { get; }

    public ReadOnlySpan<int> Copies { get; }

    public ReadOnlySpan<DirEntry> Directions { get; }
}

internal interface IScanSink<TPayload>
    where TPayload : unmanaged
{
    /// <summary>对每个含 ≥ 2 个副本的组，在扇区分析之后、重连之前调用；使用方自行复制所需数据。</summary>
    public void Sector(in GroupView group, ReadOnlySpan<DirEntry> directions, SectorFlags flags);

    /// <summary>只对扇区检查全部通过的组调用，在状态更新之前。</summary>
    public void Rewire(in GroupView group, ref ScanWorkspace<TPayload> ws);

    public void AfterEvent(in EventView ev, Span<TPayload> payload);
}

/// <summary>不需要回调的使用方。</summary>
internal struct NoSink<TPayload> : IScanSink<TPayload>
    where TPayload : unmanaged
{
    public readonly void Sector(in GroupView group, ReadOnlySpan<DirEntry> directions, SectorFlags flags)
    {
    }

    public readonly void Rewire(in GroupView group, ref ScanWorkspace<TPayload> ws)
    {
    }

    public readonly void AfterEvent(in EventView ev, Span<TPayload> payload)
    {
    }
}

/// <summary>元素的种类。</summary>
internal enum ScanElementKind : byte
{
    None = 0,
    Ring = 1,
    Vertex = 2,
    Edge = 3,
}

/// <summary>涉及的元素：输入编号下的（环，边）、（环，顶点）或环。</summary>
internal readonly record struct ScanElement(ScanElementKind Kind, int Ring, int Index)
{
    public static ScanElement None => default;

    public bool IsNone => Kind == ScanElementKind.None;

    /// <summary>规范编号字典序：（环，序号，种类）。</summary>
    public static int Compare(ScanElement a, ScanElement b)
    {
        if (a.IsNone || b.IsNone)
        {
            return a.IsNone == b.IsNone ? 0 : a.IsNone ? 1 : -1;
        }

        int c = a.Ring.CompareTo(b.Ring);
        if (c != 0)
        {
            return c;
        }

        c = a.Index.CompareTo(b.Index);
        return c != 0 ? c : ((int)a.Kind).CompareTo((int)b.Kind);
    }
}

/// <summary>
/// 一处违例：种类、子类、违例点、最多 4 项元素（另有个数），以及扫描器内部的全局号（边 c 为 c → next[c]）。
/// 违例点：<see cref="Point"/> 为报告用的点——FirstDetected 下是检测事件点，MinInEventOrder 下是几何点；<see cref="EventPoint"/> 恒为检测事件点。Orientation 无点。
/// </summary>
internal readonly record struct ScanViolation(ScanViolationKind Kind, ScanPoint Point, ScanElement A, ScanElement B)
{
    public ScanElement C { get; init; }

    public ScanElement D { get; init; }

    /// <summary>非空元素的个数（0～4）。</summary>
    public int Count => (A.IsNone ? 0 : 1) + (B.IsNone ? 0 : 1) + (C.IsNone ? 0 : 1) + (D.IsNone ? 0 : 1);

    public ScanPoint EventPoint { get; init; }

    public ScanOverlapSubtype Subtype { get; init; }

    public int IdA { get; init; } = -1;

    public int IdB { get; init; } = -1;

    public bool SameRing { get; init; }

    /// <summary>违例点为顶点时所在的组；否则 −1。</summary>
    public int Group { get; init; } = -1;

    public int WindingValue { get; init; }

    public bool IsNone => Kind == ScanViolationKind.None;

    public bool IsConditional => Kind is ScanViolationKind.Orientation or ScanViolationKind.Alternation or ScanViolationKind.Winding or ScanViolationKind.Nesting;

    /// <summary>全序：确定类按（违例点，种类，元素）；条件类之间先按种类（方向 → 卷绕 → 交替 → 嵌套），同种类内按（违例点，元素），方向无违例点、只按元素（环号）。确定类与条件类相比时（只在不推迟条件类时出现）先比违例点，方向排在最前。</summary>
    public static int Compare(in ScanViolation a, in ScanViolation b)
    {
        int c;
        if (a.IsConditional && b.IsConditional)
        {
            c = ((int)a.Kind).CompareTo((int)b.Kind);
            if (c != 0)
            {
                return c;
            }

            if (a.Kind != ScanViolationKind.Orientation)
            {
                c = ScanPoint.CompareEventOrder(a.Point, b.Point);
                if (c != 0)
                {
                    return c;
                }
            }

            return CompareElements(a, b);
        }

        bool ao = a.Kind == ScanViolationKind.Orientation;
        bool bo = b.Kind == ScanViolationKind.Orientation;
        if (ao || bo)
        {
            return ao ? -1 : 1;
        }

        c = ScanPoint.CompareEventOrder(a.Point, b.Point);
        if (c != 0)
        {
            return c;
        }

        c = ((int)a.Kind).CompareTo((int)b.Kind);
        if (c != 0)
        {
            return c;
        }

        return CompareElements(a, b);
    }

    /// <summary>同一事件上检出的违例之间（FirstDetected）：种类序号（确定类先于条件类），再元素。</summary>
    public static int CompareAtEvent(in ScanViolation a, in ScanViolation b)
    {
        int c = ((int)a.Kind).CompareTo((int)b.Kind);
        return c != 0 ? c : CompareElements(a, b);
    }

    /// <summary>同一条件种类内（DeferConditional）：违例点事件序，再元素。</summary>
    public static int CompareWithinKind(in ScanViolation a, in ScanViolation b)
    {
        if (a.Kind != ScanViolationKind.Orientation)
        {
            int c = ScanPoint.CompareEventOrder(a.EventPoint, b.EventPoint);
            if (c != 0)
            {
                return c;
            }
        }

        return CompareElements(a, b);
    }

    private static int CompareElements(in ScanViolation a, in ScanViolation b)
    {
        int c = ScanElement.Compare(a.A, b.A);
        if (c != 0)
        {
            return c;
        }

        c = ScanElement.Compare(a.B, b.B);
        if (c != 0)
        {
            return c;
        }

        c = ScanElement.Compare(a.C, b.C);
        return c != 0 ? c : ScanElement.Compare(a.D, b.D);
    }
}

/// <summary>结果状态。</summary>
internal enum ScanStatus
{
    Pass = 0,
    Violation = 1,
    Internal = 2,
}

/// <summary>内部错误检查点（使用方映射为 E-GEO-INTERNAL 或 E-VOR-INCONSISTENT）。</summary>
internal enum ScanCheckpoint
{
    None = 0,

    /// <summary>经过 p 的段中以 p 为上端点的边数与方向表的下行项数不符。</summary>
    DownBlockMismatch = 1,
}

/// <summary>扫描结果（值类型）。各环面积符号、卷绕标号与方向表留在工作区中作为数据。</summary>
internal readonly record struct ScanResult(ScanStatus Status, ScanViolation Violation, ScanCheckpoint Checkpoint)
{
    public static ScanResult Pass => default;
}

internal enum StrictFailKind
{
    None = 0,
    Interleave = 1,
    Containment = 2,
}
