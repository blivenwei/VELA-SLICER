using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Geo;

/// <summary>带孔多边形：一个外轮廓与若干孔。规范形式下外轮廓逆时针、孔顺时针，各环起点为字典序最小顶点，孔按 <see cref="Canonical.CompareRings"/> 排序。不可变。</summary>
public sealed class Polygon
{
    private readonly Point2[] _outer;
    private readonly Point2[][] _holes;

    private Polygon(Point2[] outer, Point2[][] holes)
    {
        _outer = outer;
        _holes = holes;
    }

    public ReadOnlySpan<Point2> Outer => _outer;

    public int HoleCount => _holes.Length;

    public ReadOnlySpan<Point2> Hole(int index) => _holes[index];

    /// <summary>由简单环构造规范形式的多边形。前置条件：外轮廓与各孔都是简单环、面积非零；嵌套关系由调用方保证（调试构建不检查）。输入数组被复制。</summary>
    public static Polygon Create(ReadOnlySpan<Point2> outer, IReadOnlyList<Point2[]> holes)
    {
        ArgumentNullException.ThrowIfNull(holes);
        if (GeoBackendSelection.IsLibrary)
        {
            return CreateLight(outer, holes);
        }

        var rings = new List<Point2[]>(holes.Count + 1) { outer.ToArray() };
        rings.AddRange(holes);
        List<Point2[]> split = Canonical.SplitAtForeignVertices(rings);
        return Create(split[0], split.GetRange(1, split.Count - 1), Canonical.ContactPoints(split));
    }

    /// <summary>同上，<paramref name="protectedSorted"/> 为集合级的接触坐标（<see cref="Canonical.ContactPoints"/>），其中的共线顶点保留。</summary>
    internal static Polygon Create(ReadOnlySpan<Point2> outer, IReadOnlyList<Point2[]> holes, ReadOnlySpan<Point2> protectedSorted)
    {
        ArgumentNullException.ThrowIfNull(holes);
        Point2[] o = CanonicalRing(outer, RingRole.Outer, protectedSorted);
        var hs = new Point2[holes.Count][];
        for (int i = 0; i < hs.Length; i++)
        {
            hs[i] = CanonicalRing(holes[i], RingRole.Hole, protectedSorted);
        }

        StableSort.Sort(hs, RingComparer.Instance);
        return new Polygon(o, hs);
    }

    /// <summary>库直调后端下的轻量构造：不拆边、不删共线点、不改起点与孔序（原版 ExPolygon 直接持有给定的环）；只按角色定方向（外轮廓逆时针、孔顺时针，面积为 0 的环不动），丢弃顶点数 &lt; 3 的孔。输入数组被复制。</summary>
    internal static Polygon CreateLight(ReadOnlySpan<Point2> outer, IReadOnlyList<Point2[]> holes)
    {
        Point2[] o = Oriented(outer, wantCcw: true);
        var hs = new List<Point2[]>(holes.Count);
        foreach (Point2[] h in holes)
        {
            if (h is { Length: >= 3 })
            {
                hs.Add(Oriented(h, wantCcw: false));
            }
        }

        return new Polygon(o, [.. hs]);
    }

    private static Point2[] Oriented(ReadOnlySpan<Point2> ring, bool wantCcw)
    {
        Point2[] a = ring.ToArray();
        Int128 area = Predicates.SignedArea2(a);
        if ((wantCcw && area < 0) || (!wantCcw && area > 0))
        {
            Array.Reverse(a);
        }

        return a;
    }

    /// <summary>可信构造：环已是规范形式、孔已按 <see cref="Canonical.CompareRings"/> 排序，不再规范化。只供区域管线使用；数组所有权转移给本实例。</summary>
    internal static Polygon CreateTrusted(Point2[] outer, Point2[][] holes) => new(outer, holes);

    /// <summary>整体平移：环序、起点、孔序不变（规范形式对平移不变）。</summary>
    internal Polygon Translated(long dx, long dy) => new(Shift(_outer, dx, dy), Array.ConvertAll(_holes, h => Shift(h, dx, dy)));

    internal static Point2[] Shift(ReadOnlySpan<Point2> ring, long dx, long dy)
    {
        var moved = new Point2[ring.Length];
        for (int i = 0; i < moved.Length; i++)
        {
            moved[i] = new Point2(ring[i].X + dx, ring[i].Y + dy);
        }

        return moved;
    }

    /// <summary>外轮廓与孔都满足规范形式，且孔有序。</summary>
    public bool IsCanonical() => !Canonical.HasUnsplitContact(Rings()) && IsCanonical(Canonical.ContactPoints(Rings()));

    internal bool IsCanonical(ReadOnlySpan<Point2> protectedSorted)
    {
        if (!Canonical.IsCanonicalRing(_outer, RingRole.Outer, protectedSorted))
        {
            return false;
        }

        for (int i = 0; i < _holes.Length; i++)
        {
            if (!Canonical.IsCanonicalRing(_holes[i], RingRole.Hole, protectedSorted))
            {
                return false;
            }

            if (i > 0 && Canonical.CompareRings(_holes[i - 1], _holes[i]) >= 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>二倍面积（外轮廓减孔），精确。仅供 GEO、测试与验收工具。</summary>
    internal Int128 Area2()
    {
        Int128 area = Predicates.SignedArea2(_outer);
        foreach (Point2[] h in _holes)
        {
            area += Predicates.SignedArea2(h); // 孔为顺时针，面积为负
        }

        return area;
    }

    internal static int Compare(Polygon a, Polygon b)
    {
        int c = Canonical.CompareRings(a._outer, b._outer);
        if (c != 0)
        {
            return c;
        }

        int n = Math.Min(a._holes.Length, b._holes.Length);
        for (int i = 0; i < n; i++)
        {
            c = Canonical.CompareRings(a._holes[i], b._holes[i]);
            if (c != 0)
            {
                return c;
            }
        }

        return a._holes.Length.CompareTo(b._holes.Length);
    }

    internal List<Point2[]> Rings()
    {
        var rings = new List<Point2[]>(_holes.Length + 1) { _outer };
        rings.AddRange(_holes);
        return rings;
    }

    private static Point2[] CanonicalRing(ReadOnlySpan<Point2> ring, RingRole role, ReadOnlySpan<Point2> protectedSorted)
    {
        Point2[] copy = ring.ToArray();
        int n = Canonical.NormalizeRing(copy, knownSimple: true, protectedSorted);
        if (n == 0)
        {
            throw new ArgumentException("ring degenerates to fewer than 3 vertices or zero area", nameof(ring));
        }

        Point2[] r = copy.AsSpan(0, n).ToArray();
        Canonical.Canonicalize(r, role);
        return r;
    }

    private sealed class RingComparer : IComparer<Point2[]>
    {
        public static RingComparer Instance { get; } = new();

        public int Compare(Point2[]? x, Point2[]? y) => Canonical.CompareRings(x, y);
    }
}

/// <summary>多边形集合的规范形式：多边形按外轮廓（再按孔）的环序排序。跨模块传递、落盘、指纹与确定性比对一律使用规范形式；<see cref="WriteCanonicalBytes"/> 给出唯一的字节表示。</summary>
public sealed class PolygonSet
{
    private readonly Polygon[] _polygons;

    private PolygonSet(Polygon[] polygons) => _polygons = polygons;

    public static PolygonSet Empty { get; } = new([]);

    /// <summary>管线标记：只由区域管线在 P6 设置，记录生成时的面积过滤与简化参数。不进入规范字节；只用于跳过幂等快速通道的完整检查，不带标记的同一几何走完整检查，结果字节相同。</summary>
    internal PipelineStamp? Stamp { get; private init; }

    /// <summary>可信构造：精确后端（P6）的多边形已规范且排序；库直调后端的结果保持库序、不规范。不作规范性断言（精确管线的规范性由其专项测试断言）。</summary>
    internal static PolygonSet CreateTrusted(Polygon[] sorted, PipelineStamp? stamp) => new(sorted) { Stamp = stamp };

    /// <summary>整体平移：多边形、环与顶点的次序不变，管线标记照带。空集返回同一对象。</summary>
    internal PolygonSet Translated(long dx, long dy) =>
        _polygons.Length == 0 ? this : new PolygonSet(Array.ConvertAll(_polygons, p => p.Translated(dx, dy))) { Stamp = Stamp };

    /// <summary>原版次序容器：多边形保持给定的环、点序与次序，不规范、不排序，任何后端下都不作规范性断言。只供照搬原版、自带 Clipper1 移植的模块（文字引擎 Emboss / EmbossHeal）承载其结果；这些结果从不满足 <see
    /// cref="CreateTrusted"/> 的规范前提。数组所有权转移给本实例。</summary>
    internal static PolygonSet CreateRaw(Polygon[] polygons) => new(polygons);

    public int Count => _polygons.Length;

    public Polygon this[int index] => _polygons[index];

    /// <summary>由原始环构造规范集合：接触坐标在整个集合范围内计算，各多边形规范化后排序。前置条件同 <see cref="Polygon.Create(ReadOnlySpan{Point2}, IReadOnlyList{Point2[]})"/>。</summary>
    public static PolygonSet Create(IReadOnlyList<(Point2[] Outer, Point2[][] Holes)> polygons)
    {
        ArgumentNullException.ThrowIfNull(polygons);
        if (GeoBackendSelection.IsLibrary)
        {
            // 库直调后端：轻量构造，保持给定次序（原版 ExPolygons 不排序、不拆接触）。
            var light = new Polygon[polygons.Count];
            for (int i = 0; i < light.Length; i++)
            {
                light[i] = Polygon.CreateLight(polygons[i].Outer, polygons[i].Holes);
            }

            return new PolygonSet(light);
        }

        // 1) 在接触处拆边，使所有接触都成为共享顶点；2) 集合级接触坐标；3) 逐环规范化（接触点保留）。
        // 这样无论从原始环还是从已构造的多边形出发，同一几何得到同一规范形式。
        var rings = new List<Point2[]>();
        foreach ((Point2[] outer, Point2[][] holes) in polygons)
        {
            rings.Add(outer);
            rings.AddRange(holes);
        }

        List<Point2[]> split = Canonical.SplitAtForeignVertices(rings);
        Point2[] contacts = Canonical.ContactPoints(split);
        var built = new Polygon[polygons.Count];
        int cursor = 0;
        for (int i = 0; i < built.Length; i++)
        {
            Point2[] outer = split[cursor++];
            var holes = new Point2[polygons[i].Holes.Length][];
            for (int h = 0; h < holes.Length; h++)
            {
                holes[h] = split[cursor++];
            }

            built[i] = Polygon.Create(outer, holes, contacts);
        }

        StableSort.Sort(built, PolygonComparer.Instance);
        return new PolygonSet(built);
    }

    public static PolygonSet Create(IReadOnlyList<Polygon> polygons)
    {
        ArgumentNullException.ThrowIfNull(polygons);
        if (GeoBackendSelection.IsLibrary)
        {
            var copy = new Polygon[polygons.Count];
            for (int i = 0; i < copy.Length; i++)
            {
                copy[i] = polygons[i] ?? throw new ArgumentException("null polygon", nameof(polygons));
            }

            return new PolygonSet(copy); // Polygon 不可变，直接共用
        }


        // 经由原始环重建：多边形之间的接触在集合级才可见，逐个构造时可能已被当作冗余点删除。
        var raw = new List<(Point2[] Outer, Point2[][] Holes)>(polygons.Count);
        foreach (Polygon? p in polygons)
        {
            if (p is null)
            {
                throw new ArgumentException("null polygon", nameof(polygons));
            }

            var holes = new Point2[p.HoleCount][];
            for (int h = 0; h < holes.Length; h++)
            {
                holes[h] = p.Hole(h).ToArray();
            }

            raw.Add((p.Outer.ToArray(), holes));
        }

        return Create(raw);
    }

    public bool IsCanonical()
    {
        var rings = new List<Point2[]>();
        foreach (Polygon p in _polygons)
        {
            rings.AddRange(p.Rings());
        }

        if (Canonical.HasUnsplitContact(rings))
        {
            return false; // 顶点落在另一环的边内部：规范形式要求接触为共享顶点
        }

        Point2[] contacts = Canonical.ContactPoints(rings);
        for (int i = 0; i < _polygons.Length; i++)
        {
            if (!_polygons[i].IsCanonical(contacts) || (i > 0 && Polygon.Compare(_polygons[i - 1], _polygons[i]) >= 0))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>总二倍面积（精确）。仅供 GEO、测试与验收工具。</summary>
    internal Int128 Area2()
    {
        Int128 sum = Int128.Zero;
        foreach (Polygon p in _polygons)
        {
            sum += p.Area2();
        }

        return sum;
    }

    /// <summary>规范字节表示：版本字节 1；uint32 多边形数；每个多边形：uint32 孔数，然后外轮廓与各孔依次为 uint32 顶点数 + 顶点（int64 X、int64 Y，小端）。同一几何逐字节唯一。</summary>
    public void WriteCanonicalBytes(IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        Span<byte> head = writer.GetSpan(5);
        head[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(head[1..], (uint)_polygons.Length);
        writer.Advance(5);
        foreach (Polygon p in _polygons)
        {
            Span<byte> h = writer.GetSpan(4);
            BinaryPrimitives.WriteUInt32LittleEndian(h, (uint)p.HoleCount);
            writer.Advance(4);
            WriteRing(writer, p.Outer);
            for (int i = 0; i < p.HoleCount; i++)
            {
                WriteRing(writer, p.Hole(i));
            }
        }
    }

    private static void WriteRing(IBufferWriter<byte> writer, ReadOnlySpan<Point2> ring)
    {
        Span<byte> span = writer.GetSpan(4 + (16 * ring.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(span, (uint)ring.Length);
        int pos = 4;
        foreach (Point2 v in ring)
        {
            BinaryPrimitives.WriteInt64LittleEndian(span[pos..], v.X);
            BinaryPrimitives.WriteInt64LittleEndian(span[(pos + 8)..], v.Y);
            pos += 16;
        }

        writer.Advance(pos);
    }

    private sealed class PolygonComparer : IComparer<Polygon>
    {
        public static PolygonComparer Instance { get; } = new();

        public int Compare(Polygon? x, Polygon? y) => Polygon.Compare(x!, y!);
    }
}

internal readonly record struct PipelineStamp(long MinArea, long MinHoleArea, long SimplifyTolerance);
