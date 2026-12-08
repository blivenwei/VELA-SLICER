using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill;

/// <summary>P6 的区域运算封装：⊓ = Intersection(NonZero, NonZero)，− = Difference；
/// 快捷路径（精确、不改变结果）：规范字节相同时 X ⊓ X = X、X − X = ∅；包围盒不相交时交为 ∅、差为被减数。</summary>
internal sealed class InfillGeometry
{
    private readonly RegionOptions _ro;

    /// <summary>交的备忘（<see cref="WithInterMemo"/>）：<see cref="InterRecorded"/> 记下的 (A, B) → A ⊓ B，按实例相同取回；交是输入的纯函数，取回与重算逐字节相同。</summary>
    private readonly List<(PolygonSet A, PolygonSet B, PolygonSet R)>? _interMemo;

    public InfillGeometry(GeoWorkspace? workspace, CancellationToken ct)
    {
        _ro = new RegionOptions { MinArea = 0, SimplifyTolerance = 0, AssumeCanonical = true, Workspace = workspace, CancellationToken = ct };
        Cancellation = ct;
    }

    private InfillGeometry(RegionOptions ro, bool memo, CancellationToken ct)
    {
        _ro = ro;
        Cancellation = ct;
        _interMemo = memo ? [] : null;
    }

    public CancellationToken Cancellation { get; }

    /// <summary>同一工作区与取消令牌、但不假定输入已规范化的选项（任意闭合环、自交环的非零求并用）。</summary>
    internal RegionOptions RawOptions => _ro with { AssumeCanonical = false };

    /// <summary>本实例的区域运算选项（供公用几何步骤，如 <see cref="GapFill"/>）。</summary>
    public RegionOptions Options => _ro;

    /// <summary>同一工作区与选项、带交备忘的新实例（单线程内用：互裁求出的各面 ⊓ 填充区，出线时同一对实例直接取回）。</summary>
    internal InfillGeometry WithInterMemo() => new(_ro, memo: true, Cancellation);

    public PolygonSet Inter(PolygonSet a, PolygonSet b)
    {
        if (_interMemo is { } memo)
        {
            foreach ((PolygonSet ma, PolygonSet mb, PolygonSet mr) in memo)
            {
                if (ReferenceEquals(ma, a) && ReferenceEquals(mb, b))
                {
                    return mr;
                }
            }
        }

        return InterCore(a, b);
    }

    /// <summary>同 <see cref="Inter"/>，有备忘时记下结果供后面同一对实例的 <see cref="Inter"/> 取回。</summary>
    internal PolygonSet InterRecorded(PolygonSet a, PolygonSet b)
    {
        PolygonSet r = Inter(a, b);
        if (_interMemo is { } memo && a.Count > 0 && b.Count > 0)
        {
            memo.Add((a, b, r));
        }

        return r;
    }

    private PolygonSet InterCore(PolygonSet a, PolygonSet b)
    {
        if (a.Count == 0 || b.Count == 0 || !BoxesOverlap(Box(a), Box(b)))
        {
            return PolygonSet.Empty;
        }

        if (Same(a, b))
        {
            return a;
        }

        return RegionOps.Intersection(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(b), FillRule.NonZero, _ro);
    }

    /// <summary>二倍面积 |<paramref name="a"/> ⊓ <paramref name="b"/>|，只要面积或空否的调用方用：<paramref name="b"/> 先按 <paramref name="a"/> 的包围盒精确预筛
    /// （<see cref="NearBox"/>，面积与 <see cref="Inter"/> 至多差取整量级，空否不变；库直调后端的输出多边形次序可能随输入变，所以只用于面积）。<paramref name="a"/> 宜为小者（逐岛对整层）。</summary>
    public Int128 InterArea2(PolygonSet a, PolygonSet b)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return 0;
        }

        if (Same(a, b))
        {
            return Exact.Area2(a);
        }

        PolygonSet near = NearBox.Select(b, Box(a));
        return near.Count == 0 ? 0 : Exact.Area2(RegionOps.Intersection(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(near), FillRule.NonZero, _ro));
    }

    public PolygonSet Diff(PolygonSet a, PolygonSet b)
    {
        if (a.Count == 0)
        {
            return PolygonSet.Empty;
        }

        if (b.Count == 0 || !BoxesOverlap(Box(a), Box(b)))
        {
            return a;
        }

        if (Same(a, b))
        {
            return PolygonSet.Empty;
        }

        return RegionOps.Difference(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(b), FillRule.NonZero, _ro);
    }

    /// <summary>并：参与者只有一个非空集合时直接取它（幂等）。</summary>
    public PolygonSet Union(IReadOnlyList<PolygonSet> sets)
    {
        var nonEmpty = new List<PolygonSet>();
        foreach (PolygonSet s in sets)
        {
            if (s.Count > 0)
            {
                nonEmpty.Add(s);
            }
        }

        if (nonEmpty.Count == 0)
        {
            return PolygonSet.Empty;
        }

        if (nonEmpty.Count == 1)
        {
            return nonEmpty[0];
        }

        var rings = new List<Point2[]>();
        foreach (PolygonSet s in nonEmpty)
        {
            rings.AddRange(Rings(s));
        }

        return RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, _ro);
    }

    /// <summary>round 偏置，圆弧容差 1000 nm；delta &lt; 0 内缩。</summary>
    public PolygonSet Offset(PolygonSet a, long delta)
    {
        if (a.Count == 0)
        {
            return PolygonSet.Empty;
        }

        if (delta == 0)
        {
            return a;
        }

        return RegionOps.Offset(RingInput.FromSet(a), delta, new OffsetOptions { Join = JoinKind.Round, ArcTolerance = 1000, Region = _ro });
    }

    /// <summary>miter 偏置，斜接限 3（原版 ExPolygonWithOffset 的两圈）；delta &lt; 0 内缩。</summary>
    public PolygonSet OffsetMiter(PolygonSet a, long delta) => OffsetMiter(a, delta, 3.0);

    /// <summary>miter 偏置，给定斜接限；delta &lt; 0 内缩。</summary>
    public PolygonSet OffsetMiter(PolygonSet a, long delta, double miterLimit)
    {
        if (a.Count == 0)
        {
            return PolygonSet.Empty;
        }

        if (delta == 0)
        {
            return a;
        }

        return RegionOps.Offset(RingInput.FromSet(a), delta, new OffsetOptions { Join = JoinKind.Miter, MiterLimit = miterLimit, Region = _ro });
    }

    /// <summary>square 偏置（原版 jtSquare）；delta &lt; 0 内缩。</summary>
    public PolygonSet OffsetSquare(PolygonSet a, long delta)
    {
        if (a.Count == 0)
        {
            return PolygonSet.Empty;
        }

        if (delta == 0)
        {
            return a;
        }

        return RegionOps.Offset(RingInput.FromSet(a), delta, new OffsetOptions { Join = JoinKind.Square, Region = _ro });
    }

    /// <summary>环（任意走向，非零环绕）miter 偏置后的并（斜接限 3）：原版 offset(Polygons) 的口径。</summary>
    public PolygonSet OffsetRingsMiter(IReadOnlyList<Point2[]> rings, long delta)
    {
        if (rings.Count == 0)
        {
            return PolygonSet.Empty;
        }

        return RegionOps.Offset(RingInput.FromRings(rings), delta, new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = _ro });
    }

    /// <summary>环（任意走向）的非零环绕并，结果为规范形式。</summary>
    public PolygonSet UnionRings(IReadOnlyList<Point2[]> rings) =>
        rings.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, _ro);

    /// <summary>折线落在 <paramref name="area"/> 内的部分（原版 intersection_pl）。</summary>
    public List<Point2[]> ClipLinesInside(IReadOnlyList<Point2[]> lines, PolygonSet area)
    {
        var result = new List<Point2[]>();
        if (lines.Count == 0 || area.Count == 0)
        {
            return result;
        }

        PolylineSet inside = RegionOps.ClipPolylines(PolylineInput.FromLines(lines), RingInput.FromSet(area), FillRule.NonZero, ClipKeep.Inside, _ro);
        for (int i = 0; i < inside.Count; i++)
        {
            if (inside[i].Length >= 2)
            {
                result.Add(inside[i].ToArray());
            }
        }

        return result;
    }

    public List<Point2[]> ClipLinesOutside(IReadOnlyList<Point2[]> lines, PolygonSet area)
    {
        if (lines.Count == 0 || area.Count == 0)
        {
            return [.. lines];
        }

        var result = new List<Point2[]>();
        PolylineSet outside = RegionOps.ClipPolylines(PolylineInput.FromLines(lines), RingInput.FromSet(area), FillRule.NonZero, ClipKeep.Outside, _ro);
        for (int i = 0; i < outside.Count; i++)
        {
            if (outside[i].Length >= 2)
            {
                result.Add(outside[i].ToArray());
            }
        }

        return result;
    }

    /// <summary>线段整段在 <paramref name="area"/> 内（含边界）：原版 ExPolygon::contains(Line)——包围盒不相交即否，否则看线段减去区域是否为空〔照 Lix ExPolygon.cpp〕。</summary>
    public bool ContainsSegment(PolygonSet area, Point2 a, Point2 b)
    {
        if (area.Count == 0)
        {
            return false;
        }

        BoundingBox2 box = Box(area);
        if (Math.Max(a.X, b.X) < box.Min.X || Math.Min(a.X, b.X) > box.Max.X || Math.Max(a.Y, b.Y) < box.Min.Y || Math.Min(a.Y, b.Y) > box.Max.Y)
        {
            return false;
        }

        PolylineSet outside = RegionOps.ClipPolylines(PolylineInput.FromLines([[a, b]]), RingInput.FromSet(area), FillRule.NonZero, ClipKeep.Outside, _ro);
        return outside.Count == 0;
    }

    public static List<Point2[]> Rings(PolygonSet s)
    {
        var rings = new List<Point2[]>();
        for (int i = 0; i < s.Count; i++)
        {
            Polygon p = s[i];
            rings.Add(p.Outer.ToArray());
            for (int h = 0; h < p.HoleCount; h++)
            {
                rings.Add(p.Hole(h).ToArray());
            }
        }

        return rings;
    }

    public static BoundingBox2 Box(PolygonSet s)
    {
        BoundingBox2 b = BoundingBox2.Empty;
        for (int i = 0; i < s.Count; i++)
        {
            foreach (Point2 p in s[i].Outer)
            {
                b = b.Include(p);
            }
        }

        return b;
    }

    public static bool BoxesOverlap(BoundingBox2 a, BoundingBox2 b) =>
        !a.IsEmpty && !b.IsEmpty && a.Min.X <= b.Max.X && b.Min.X <= a.Max.X && a.Min.Y <= b.Max.Y && b.Min.Y <= a.Max.Y;

    public static bool Same(PolygonSet a, PolygonSet b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        // 库直调后端的结果不是规范形式，同一区域可有不同字节，按字节判等既不可靠也费时：只认同一实例。
        if (GeoBackendSelection.IsLibrary)
        {
            return false;
        }

        return Bytes(a).AsSpan().SequenceEqual(Bytes(b));
    }

    public static byte[] Bytes(PolygonSet s)
    {
        var w = new ArrayBufferWriter<byte>();
        s.WriteCanonicalBytes(w);
        return w.WrittenSpan.ToArray();
    }

    public static PolygonSet Island(PolygonSet region, int q) => PolygonSet.Create([region[q]]);
}
