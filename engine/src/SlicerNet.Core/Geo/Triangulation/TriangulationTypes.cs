using System;
using System.Buffers;
using System.Globalization;
using System.Text;

namespace SlicerNet.Core.Geo.Triangulation;

/// <summary>调用方索引：环号与环内顶点号，按调用方给出的顺序，从 0 起。</summary>
public readonly record struct VertexRef(int Ring, int Vertex);

public readonly record struct TriangleCorner(Point2 Point, VertexRef Ref);

public readonly record struct Triangle(TriangleCorner A, TriangleCorner B, TriangleCorner C);

/// <summary>结果状态。</summary>
public enum TriangulationStatus
{
    Ok = 0,

    PreconditionViolated = 1,

    /// <summary>内部错误（原因码 E-GEO-INTERNAL）。</summary>
    InternalError = 2,
}

/// <summary>子类与内部检查点（只供诊断，不属于规格）。</summary>
public enum TriDetail
{
    None = 0,
    Tri01TooFewVertices,
    Tri01ResourceLimit,
    Tri02OutOfDomain,
    Tri03RepeatedVertex,
    Tri04ZeroArea,
    Tri05DuplicateVertex,
    Tri05Fold,
    Tri05Intersection,
    Tri06VertexOnEdge,
    Tri07Crossing,
    Tri07Overlap,
    Tri07Interleave,
    Tri08SectorContainment,
    Tri08Winding,
    InternalT3RunMismatch = 100,
    InternalT3DecompositionInconsistent,
    InternalT4DuplicateCoordinateInFace,
    InternalT4NonPositiveTriangle,
    InternalT4FaceTraversal,
    InternalT5CountMismatch,
    InternalT4FaceNotMonotone,
    InternalT3WindingInconsistent,
    InternalSingleRingCategory,
}

/// <summary>位置的对象种类。</summary>
public enum TriLocationKind
{
    None = 0,
    Ring = 1,
    Vertex = 2,
    Edge = 3,
}

/// <summary>一处位置（调用方索引）。Kind = Ring 时 Index 无意义（为 0）。</summary>
public readonly record struct TriLocation(TriLocationKind Kind, int Ring, int Index)
{
    public static TriLocation None => default;

    public static TriLocation OfRing(int ring) => new(TriLocationKind.Ring, ring, 0);

    public static TriLocation OfVertex(int ring, int vertex) => new(TriLocationKind.Vertex, ring, vertex);

    public static TriLocation OfEdge(int ring, int edge) => new(TriLocationKind.Edge, ring, edge);

    internal static int CompareRingIndex(TriLocation a, TriLocation b)
    {
        int c = a.Ring.CompareTo(b.Ring);
        return c != 0 ? c : a.Index.CompareTo(b.Index);
    }
}

/// <summary>错误描述（不分配）。<see cref="Code"/> 取自 <see cref="GeoErrorCode"/>（TRI-01～TRI-08，内部错误为
/// E-GEO-INTERNAL）。两处位置的次序：同种对象按（环号，序号）字典序；TRI-06 为（顶点，边），TRI-08 为（孔，另一个环）。</summary>
public readonly record struct TriangulationError(string Code, TriDetail Detail, TriLocation First, TriLocation Second)
{
    public GeoErrorCategory Category => Code is null ? 0 : GeoErrorCode.CategoryOf(Code);

    /// <summary>
    /// 稳定契约：TRI-01 的资源上限子类（顶点总数 &gt; 2^26）。此时不带位置。
    /// 与 <see cref="Detail"/> 不同，本属性属于规格。
    /// </summary>
    public bool IsResourceLimit { get; init; }

    /// <summary>内部错误时的输入摘要：顶点总数。</summary>
    public int N { get; init; }

    /// <summary>内部错误时的输入摘要：孔数。</summary>
    public int H { get; init; }

    internal static TriangulationError Pair(string code, TriDetail detail, TriLocation a, TriLocation b) =>
        TriLocation.CompareRingIndex(a, b) <= 0 ? new(code, detail, a, b) : new(code, detail, b, a);

    public void FormatMessage(IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var sb = new StringBuilder();
        sb.Append(Code).Append(' ').Append(Detail.ToString());
        if (Code == GeoErrorCode.Internal)
        {
            sb.Append(" module=TRI n=").Append(N.ToString(CultureInfo.InvariantCulture)).Append(" h=").Append(H.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            Append(sb, First);
            Append(sb, Second);
        }

        string text = sb.ToString();
        Span<byte> dest = writer.GetSpan(Encoding.UTF8.GetMaxByteCount(text.Length));
        int written = Encoding.UTF8.GetBytes(text, dest);
        writer.Advance(written);
    }

    private static void Append(StringBuilder sb, TriLocation loc)
    {
        switch (loc.Kind)
        {
            case TriLocationKind.Ring:
                sb.Append(" ring ").Append(loc.Ring.ToString(CultureInfo.InvariantCulture));
                break;
            case TriLocationKind.Vertex:
                sb.Append(" vertex ").Append(loc.Ring.ToString(CultureInfo.InvariantCulture)).Append(':').Append(loc.Index.ToString(CultureInfo.InvariantCulture));
                break;
            case TriLocationKind.Edge:
                sb.Append(" edge ").Append(loc.Ring.ToString(CultureInfo.InvariantCulture)).Append(':').Append(loc.Index.ToString(CultureInfo.InvariantCulture));
                break;
            default:
                break;
        }
    }
}

/// <summary>三角化结果（值类型，不分配）。</summary>
public readonly record struct TriangulationResult(TriangulationStatus Status, int TriangleCount, TriangulationError Error)
{
    public bool IsOk => Status == TriangulationStatus.Ok;

    internal static TriangulationResult Success(int count) => new(TriangulationStatus.Ok, count, default);

    internal static TriangulationResult Fail(TriangulationError error) =>
        new(error.Code == GeoErrorCode.Internal ? TriangulationStatus.InternalError : TriangulationStatus.PreconditionViolated, 0, error);
}
