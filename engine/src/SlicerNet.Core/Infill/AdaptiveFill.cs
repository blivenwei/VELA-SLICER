using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Triangulation;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.Infill;

/// <summary>一个实例的自适应立方 / 支撑立方八叉树：(B) 段内部桥候选收集后建树；锚线与正式稀疏都从这里取线。实例因前段失败跳过时标为跳过，取线返回空。</summary>
internal sealed class AdaptiveSource
{
    private readonly object _gate = new();
    private AdaptiveOctree? _adaptive;
    private AdaptiveOctree? _support;
    private volatile bool _ready;
    private volatile bool _skipped;
    private (bool Support, long Z, List<Point2[]> Lines)? _last;

    /// <summary>填入两棵树（线距为 0 的图案为 null）。</summary>
    public void Set(AdaptiveOctree? adaptive, AdaptiveOctree? support)
    {
        _adaptive = adaptive;
        _support = support;
        _ready = true;
    }

    /// <summary>本实例未建树（前段失败）。</summary>
    public void Skip() => _skipped = true;

    /// <summary>层顶 <paramref name="zNm"/> 处某棵树的三族线（各岛共用；只缓存最近一层）。跳过的实例返回 null。</summary>
    public List<Point2[]>? Lines(bool support, long zNm)
    {
        if (_skipped)
        {
            return null;
        }

        if (!_ready)
        {
            throw new InvalidOperationException("internal error: adaptive cubic octree used before it was built (D-ADC-001 3.3)");
        }

        AdaptiveOctree tree = (support ? _support : _adaptive)
            ?? throw new InvalidOperationException("internal error: adaptive cubic octree missing for a region that uses the pattern (D-ADC-001 3.3)");
        lock (_gate)
        {
            if (_last is { } c && c.Support == support && c.Z == zNm)
            {
                return c.Lines;
            }
        }

        List<Point2[]> lines = tree.Lines(zNm / 1_000_000.0);
        lock (_gate)
        {
            _last = (support, zNm, lines);
        }

        return lines;
    }

    /// <summary>建树（原版 prepare_adaptive_infill_data）〔Lix `PrintObject.cpp`〕：网格三角形（nm）转到八叉树系并存成单精度，候选原面在层底 z 三角化后转到八叉树系；线距非 0 的图案各建一棵。</summary>
    public static (AdaptiveOctree? Adaptive, AdaptiveOctree? Support) Build(
        IReadOnlyList<Point3> meshNm, IReadOnlyList<(PolygonSet Surface, long BottomNm)> candidates, double adaptiveSpacing, double supportSpacing, CancellationToken ct)
    {
        if (adaptiveSpacing == 0 && supportSpacing == 0)
        {
            return (null, null);
        }

        var mesh = new List<AdaptiveOctree.Vec3>(meshNm.Count);
        foreach (Point3 v in meshNm)
        {
            AdaptiveOctree.Vec3 o = AdaptiveOctree.Apply(AdaptiveOctree.ToOctree, new AdaptiveOctree.Vec3(v.X / 1_000_000.0, v.Y / 1_000_000.0, v.Z / 1_000_000.0));
            mesh.Add(new AdaptiveOctree.Vec3((float)o.X, (float)o.Y, (float)o.Z)); // 原版 its_transform 后网格顶点为单精度
        }

        var overhangs = new List<AdaptiveOctree.Vec3>();
        foreach ((PolygonSet surface, long bottomNm) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            double z = bottomNm / 1_000_000.0;
            for (int e = 0; e < surface.Count; e++)
            {
                foreach (Point2 p in TriangulateOrShrink(surface[e], ct))
                {
                    overhangs.Add(AdaptiveOctree.Apply(AdaptiveOctree.ToOctree, new AdaptiveOctree.Vec3(p.X / 1_000_000.0, p.Y / 1_000_000.0, z)));
                }
            }
        }

        return (
            adaptiveSpacing != 0 ? AdaptiveOctree.Build(mesh, overhangs, adaptiveSpacing, supportOnly: false, ct) : null,
            supportSpacing != 0 ? AdaptiveOctree.Build(mesh, overhangs, supportSpacing, supportOnly: true, ct) : null);
    }

    /// <summary>
    /// 三角化一个候选原面。规范多边形的环可在顶点处自接触，本引擎三角化不收这种输入：此时内缩 1 nm（miter）把接触点分开后逐块三角化。
    /// 1 nm 远小于立方体相交判定的外扩 ε（1e-4 mm），只在三角形边恰与立方体面相切时可能差一个子立方体。
    /// </summary>
    private static List<Point2> TriangulateOrShrink(Polygon expolygon, CancellationToken ct)
    {
        List<Point2>? direct = Triangulate(expolygon, ct, out TriangulationResult r);
        if (direct is not null)
        {
            return direct;
        }

        var result = new List<Point2>();
        PolygonSet shrunk = new InfillGeometry(null, ct).OffsetMiter(PolygonSet.Create([expolygon]), -1);
        for (int i = 0; i < shrunk.Count; i++)
        {
            result.AddRange(Triangulate(shrunk[i], ct, out TriangulationResult again)
                ?? throw new InvalidOperationException(
                    "internal error: an internal bridge candidate surface could not be triangulated for the adaptive cubic octree (" + r.Error + "; after 1 nm shrink: " + again.Error + ")"));
        }

        return result;
    }

    private static List<Point2>? Triangulate(Polygon expolygon, CancellationToken ct, out TriangulationResult r)
    {
        int[] lengths = new int[expolygon.HoleCount + 1];
        lengths[0] = expolygon.Outer.Length;
        int total = lengths[0];
        for (int h = 0; h < expolygon.HoleCount; h++)
        {
            lengths[h + 1] = expolygon.Hole(h).Length;
            total += lengths[h + 1];
        }

        var vertices = new Point2[total];
        expolygon.Outer.CopyTo(vertices);
        int at = lengths[0];
        for (int h = 0; h < expolygon.HoleCount; h++)
        {
            expolygon.Hole(h).CopyTo(vertices.AsSpan(at));
            at += lengths[h + 1];
        }

        var tris = new Triangle[PolygonTriangulation.MaxTriangleCount(lengths)];
        r = PolygonTriangulation.Triangulate(vertices, lengths, tris, ct);
        if (!r.IsOk)
        {
            return null;
        }

        var result = new List<Point2>(3 * r.TriangleCount);
        for (int i = 0; i < r.TriangleCount; i++)
        {
            result.Add(tris[i].A.Point);
            result.Add(tris[i].B.Point);
            result.Add(tris[i].C.Point);
        }

        return result;
    }
}

/// <summary>自适应立方 / 支撑立方的单块填充〔Lix `Fill/FillBase.cpp`、`Fill/FillAdaptive.cpp`，读码后自写〕：对 A ⊖ s/2 的每个连通块，三族线裁剪、只留首尾、多于一条时 T
/// 型接头接钩，再按锚长上限串接或沿边界连接。</summary>
internal static class AdaptiveFill
{
    /// <param name="components">A ⊖ s/2 各连通块的环（已简化），每块外环在前。</param>
    public static List<Point2[]> Generate(IReadOnlyList<List<Point2[]>> components, List<Point2[]> lines, long sf, long anchorNm, long anchorMaxNm, CancellationToken ct)
    {
        var result = new List<Point2[]>();
        long hook = Math.Min(anchorNm, anchorMaxNm); // 原版 anchor_length = min(infill_anchor, infill_anchor_max)〔Lix Fill.cpp〕
        foreach (List<Point2[]> rings in components)
        {
            ct.ThrowIfCancellationRequested();
            if (rings.Count == 0 || lines.Count == 0)
            {
                continue;
            }

            PolylineSet clipped = RegionOps.ClipPolylines(
                PolylineInput.FromLines(lines), RingInput.FromRings(rings), FillRule.NonZero, ClipKeep.Inside, new RegionOptions());
            var two = new List<Point2[]>(clipped.Count);
            for (int i = 0; i < clipped.Count; i++)
            {
                Point2[] pl = clipped[i].ToArray();
                if (pl.Length >= 2)
                {
                    two.Add(pl.Length == 2 ? pl : [pl[0], pl[^1]]); // 裁剪拆开的线只留首尾（原版 multiline = 1 时的处理）
                }
            }

            if (two.Count == 0)
            {
                continue;
            }

            List<Point2[]> hooked = two.Count > 1 ? AdaptiveHooks.Connect(two, rings, sf, hook, anchorMaxNm) : two;
            if (anchorMaxNm < 50_000)
            {
                result.AddRange(hooked.Count > 1 ? ShortestPath.ChainPolylines(hooked) : hooked); // 原版 dont_connect：只串接
            }
            else
            {
                result.AddRange(BoundaryConnect.Connect(hooked, rings, sf, anchorNm, anchorMaxNm));
            }
        }

        return result;
    }
}
