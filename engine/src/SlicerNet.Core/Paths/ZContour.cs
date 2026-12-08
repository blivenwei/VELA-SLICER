using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.Walls.Seams;

namespace SlicerNet.Core.Paths;

internal readonly record struct ZaaRegion(long MinZNm, double MinimizePerimeterAngleDeg);

/// <summary>Z 抗锯齿的 Z 轮廓〔Lix 3bd21e04 `ContourZ.cpp`、`PrintObject.cpp` contour_z〕：顶面实心、熨烫、外墙与内墙路径按 0.1 mm
/// 重采样，逐点向上对整物体网格求最近命中，得到相对本层名义 Z 的偏移。网格与路径都在原版物体坐标系（<see cref="SlicePlan.ObjectFrameOrigin"/>）中按 mm 双精度计算，结果照原版四舍五入回
/// nm。</summary>
internal sealed class ZContour
{
    private const double Resolution = 0.1;      // resolution_mm
    private const double Epsilon = 1e-4;        // EPSILON
    private const double ScalingFactor = 1e-6;  // SCALING_FACTOR

    private readonly SlicePlan _plan;
    private readonly Func<RegionConfigRef, ZaaRegion?> _region;
    private readonly Dictionary<(int Obj, int Inst), InstanceMesh> _meshes;

    private ZContour(SlicePlan plan, Func<RegionConfigRef, ZaaRegion?> region, Dictionary<(int Obj, int Inst), InstanceMesh> meshes)
    {
        _plan = plan;
        _region = region;
        _meshes = meshes;
    }

    /// <param name="Origin">物体坐标系原点在热床坐标（路径坐标）中的位置；网格顶点按内部坐标（热床 + 任务偏移）减同一原点。</param>
    private sealed record InstanceMesh(SeamVisibility.Bvh Tree, Point2 Origin);

    /// <summary>为 Z 抗锯齿开着的物体的各可打印实例建网格求交树；没有时为 null。网格取全部可打印零件（原版 raw_mesh：不含负体积、修饰体）。</summary>
    internal static ZContour? Build(SlicePlan plan, Func<RegionConfigRef, ZaaRegion?> region, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(region);
        if (plan.Settings.ZaaSliceOffsets is not { Count: > 0 } offsets)
        {
            return null;
        }

        var parts = new SortedDictionary<(int Obj, int Inst), List<PreparedPart>>();
        foreach (PreparedPart p in plan.Scene.Parts)
        {
            if (p.Kind != ScenePartKind.Printable || !p.InstancePrintable || !offsets.ContainsKey(p.ObjectIndex.Value))
            {
                continue;
            }

            (int, int) k = (p.ObjectIndex.Value, p.InstanceIndex.Value);
            if (!parts.TryGetValue(k, out List<PreparedPart>? list))
            {
                list = [];
                parts.Add(k, list);
            }

            list.Add(p);
        }

        var meshes = new Dictionary<(int Obj, int Inst), InstanceMesh>();
        foreach (((int obj, int inst), List<PreparedPart> list) in parts)
        {
            ct.ThrowIfCancellationRequested();
            Point2 origin = SlicePlan.ObjectFrameOrigin(plan.Scene, obj, inst);
            int vCount = 0, tCount = 0;
            foreach (PreparedPart p in list)
            {
                vCount += p.Mesh.Vertices.Length;
                tCount += p.Mesh.Triangles.Length;
            }

            var xyz = new double[3 * vCount];
            var tri = new int[tCount];
            int vb = 0, tb = 0;
            foreach (PreparedPart p in list)
            {
                foreach (Point3 v in p.Mesh.Vertices)
                {
                    xyz[3 * vb] = (v.X - origin.X) * ScalingFactor;
                    xyz[(3 * vb) + 1] = (v.Y - origin.Y) * ScalingFactor;
                    xyz[(3 * vb) + 2] = v.Z * ScalingFactor;
                    vb++;
                }

                int baseIndex = vb - p.Mesh.Vertices.Length;
                foreach (int t in p.Mesh.Triangles)
                {
                    tri[tb++] = baseIndex + t;
                }
            }

            Point3 off = plan.Scene.TaskOffset;
            meshes.Add((obj, inst), new InstanceMesh(SeamVisibility.Bvh.ForTriangles(xyz, tri, ct), new Point2(origin.X - off.X, origin.Y - off.Y)));
        }

        return new ZContour(plan, region, meshes);
    }

    /// <summary>就地给本层各物体片段中合格的路径做 Z 轮廓（片段尚未发布）。</summary>
    internal void Apply(LayerToolpaths layer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(layer);
        foreach (ToolBlock block in layer.Blocks)
        {
            ApplyBlock(block, ct);
        }
    }

    /// <summary>一块的就地重算（同 <see cref="Apply"/>）。P7 块首重排与 brim 移块重出的块也须经此处理。</summary>
    internal void ApplyBlock(ToolBlock block, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(block);
        foreach (PathSegment segment in block.Segments)
        {
            ReadOnlySpan<ExtrusionPath> paths = segment.Paths;
            for (int i = 0; i < paths.Length; i++)
            {
                if (Contour(paths[i]) is { } contoured)
                {
                    segment.ReplacePath(i, contoured);
                }
            }

            ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>一条路径的 Z 轮廓；没有任何点偏离（|d| ≤ EPSILON）时为 null。逐段 Overhang wall
    /// 段在原版是另一条路径、不做轮廓：这里按段标记把路径分成若干连续段，各段单独处理，相邻段接点偏移不同时接点重复一次（零长段）。</summary>
    internal ExtrusionPath? Contour(ExtrusionPath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Source is not PathSource src || src.GroupLayer < 1 || src.Config is not RegionConfigRef cfg)
        {
            return null;
        }

        bool perimeter = path.Role is ExtrusionRole.OuterWall or ExtrusionRole.InnerWall;
        if (!perimeter && path.Role is not (ExtrusionRole.TopSurface or ExtrusionRole.Ironing))
        {
            return null;
        }

        if (_region(cfg) is not ZaaRegion zr)
        {
            return null;
        }

        GroupPlan g = _plan.Groups[src.Group.Value];
        if (!_meshes.TryGetValue((g.Key.ObjectIndex.Value, g.Key.Instance.Value), out InstanceMesh? mesh))
        {
            return null;
        }

        LayerSpec layer = g.Layers[src.GroupLayer];
        var setup = new Setup(
            mesh,
            Perimeter: perimeter,
            Ironing: path.Role == ExtrusionRole.Ironing,
            Height: layer.ThicknessNm * ScalingFactor,
            MinZ: zr.MinZNm * ScalingFactor,
            Angle: zr.MinimizePerimeterAngleDeg,
            HalfWidth: (float)(path.WidthNm * ScalingFactor) / 2.0,
            MeshSliceZ: (g.ZBase + layer.SliceZNm) * ScalingFactor,
            // 原版 print_z − slice_z：print_z 含筏抬升，slice_z 不含，照样带上。
            TopAboveSlice: (layer.TopNm - layer.SliceZNm + g.LiftNm) * ScalingFactor);

        (Point2[] Pts, long[] Z, bool[]? Flags)? own = Resample(setup, mesh, path.Points, path.Closed, path.OverhangSegments);
        if (path.SpiralRing is not { } ring)
        {
            return own is { } o ? path.WithContour(o.Pts, o.Z, o.Flags) : null;
        }

        // 螺旋区域墙环：原版对原环（未切开）做轮廓，写出时再切开（<see cref="ExtrusionPath.SpiralRingZNm"/>），原环同样重采样并带上偏移。
        (Point2[] Pts, long[] Z, bool[]? Flags)? r = Resample(setup, mesh, ring, true, path.SpiralRingFlags);
        if (own is null && r is null)
        {
            return null;
        }

        ExtrusionPath q = own is { } oo ? path.WithContour(oo.Pts, oo.Z, oo.Flags) : path;
        return r is { } rr ? q.WithSpiralRing(rr.Pts, rr.Flags, rr.Z) : q;
    }

    private static (Point2[] Pts, long[] Z, bool[]? Flags)? Resample(Setup setup, InstanceMesh mesh, ReadOnlySpan<Point2> src2, bool closed, IReadOnlyList<bool>? flags)
    {
        int n = src2.Length;
        int segCount = closed ? n : n - 1;
        var verts = new Point2[segCount + 1];
        for (int t = 0; t < verts.Length; t++)
        {
            verts[t] = src2[t % n];
        }

        var outPts = new List<Point2>(verts.Length * 4);
        var outZ = new List<long>(verts.Length * 4);
        var outFlags = flags is null ? null : new List<bool>(verts.Length * 4);
        bool any = false;
        int runStart = 0;
        while (runStart < segCount)
        {
            bool overhang = flags is not null && flags[runStart];
            int runEnd = runStart + 1;
            while (runEnd < segCount && (flags is not null && flags[runEnd]) == overhang)
            {
                runEnd++;
            }

            List<(double X, double Y, double D)>? run = overhang ? null : Run(setup, verts.AsSpan(runStart, runEnd - runStart + 1));
            any |= run is not null;
            if (run is null)
            {
                for (int t = runStart; t <= runEnd; t++)
                {
                    Append(outPts, outZ, outFlags, verts[t], 0, overhang, t == runStart);
                }
            }
            else
            {
                for (int t = 0; t < run.Count; t++)
                {
                    Append(outPts, outZ, outFlags, ToPoint(mesh.Origin, run[t].X, run[t].Y), ToNm(run[t].D), overhang, t == 0);
                }
            }

            runStart = runEnd;
        }

        if (!any)
        {
            return null;
        }

        if (closed)
        {
            // 闭合路径不重复首点：末点即回到首点的样点，去掉；回到首点用首点的偏移。段标记不减（末段即闭合段）。
            outPts.RemoveAt(outPts.Count - 1);
            outZ.RemoveAt(outZ.Count - 1);
        }

        return ([.. outPts], [.. outZ], outFlags is null ? null : [.. outFlags]);
    }

    /// <summary>接上一个点。每段首点与上一段末点同位：偏移相同时不重复，不同时重复（零长段）。第 k 个点进来时追加第 k − 1 段的标记。</summary>
    private static void Append(List<Point2> pts, List<long> z, List<bool>? flags, Point2 p, long dz, bool overhang, bool runFirst)
    {
        if (runFirst && pts.Count > 0)
        {
            if (z[^1] == dz && pts[^1] == p)
            {
                return;
            }
        }

        if (pts.Count > 0)
        {
            flags?.Add(runFirst ? flags.Count > 0 && flags[^1] : overhang);
        }

        pts.Add(p);
        z.Add(dz);
    }

    private readonly record struct Setup(InstanceMesh Mesh, bool Perimeter, bool Ironing, double Height, double MinZ, double Angle, double HalfWidth, double MeshSliceZ, double TopAboveSlice);

    /// <summary>一段连续折线（原版的一条 ExtrusionPath）照 contour_extrusion_path 重采样求偏移；没有任何点 |d| &gt; EPSILON 时为 null。</summary>
    private static List<(double X, double Y, double D)>? Run(in Setup s, ReadOnlySpan<Point2> verts)
    {
        if (verts.Length < 2)
        {
            return null;
        }

        var outp = new List<(double X, double Y, double D)>(verts.Length * 4);
        bool contoured = false;
        for (int k = 0; k + 1 < verts.Length; k++)
        {
            double p1x = (verts[k].X - s.Mesh.Origin.X) * ScalingFactor, p1y = (verts[k].Y - s.Mesh.Origin.Y) * ScalingFactor;
            double p2x = (verts[k + 1].X - s.Mesh.Origin.X) * ScalingFactor, p2y = (verts[k + 1].Y - s.Mesh.Origin.Y) * ScalingFactor;
            double dx = p2x - p1x, dy = p2y - p1y;
            double length = Math.Sqrt((dx * dx) + (dy * dy));
            int num = (int)Math.Ceiling(length / Resolution);
            if (num == 0)
            {
                continue;
            }

            for (int i = 0; i < num + 1; i++)
            {
                double x = p1x + (dx * i / num);
                double y = p1y + (dy * i / num);
                double d = Offset(s, x, y);
                if (Math.Abs(d) > Epsilon)
                {
                    contoured = true;
                }

                if (outp.Count >= 2 && i != 0 && DistanceToLineSquared((x, y, d), outp[^2], outp[^1]) < Epsilon * Epsilon)
                {
                    outp[^1] = (x, y, d);
                    continue;
                }

                outp.Add((x, y, d));
            }
        }

        return contoured ? outp : null;
    }

    /// <summary>一个样点的偏移 d（mm），照 contour_extrusion_path 的射线、斜面下压、范围与夹取。</summary>
    private static double Offset(in Setup s, double x, double y)
    {
        bool isHit = s.Mesh.Tree.FirstHitDistance(x, y, s.MeshSliceZ, 0.0, 0.0, 1.0, out double t, out float nx, out float ny, out float nz);
        double d = t - s.TopAboveSlice;
        double maxUp = s.MinZ;
        double minDown = -(s.Height - s.MinZ);
        if (s.Ironing)
        {
            maxUp = s.Height;
            minDown = -(s.Height + 0.1);
        }

        if (s.Perimeter && isHit)
        {
            double len = Math.Sqrt((((double)nx * nx) + ((double)ny * ny)) + ((double)nz * nz));
            double slopeRad = Math.Acos(Math.Abs(nz / len));
            double slopeDeg = slopeRad * 180.0 / Math.PI;
            if (d > minDown && s.Angle > 0 && s.Angle < slopeDeg)
            {
                double adjustment = -s.HalfWidth * Math.Sin(slopeRad);
                d += adjustment;
                if (d < minDown)
                {
                    d = minDown;
                }
            }
        }

        if (d < -s.Height || d > maxUp + 0.03)
        {
            d = 0;
        }

        if (d < minDown)
        {
            d = minDown;
        }
        else if (d > maxUp)
        {
            d = maxUp;
        }

        if (s.Perimeter && d > 0)
        {
            d = 0;
        }

        return d;
    }

    private static double DistanceToLineSquared((double X, double Y, double D) p, (double X, double Y, double D) a, (double X, double Y, double D) b)
    {
        double vx = b.X - a.X, vy = b.Y - a.Y, vz = b.D - a.D;
        double ax = p.X - a.X, ay = p.Y - a.Y, az = p.D - a.D;
        double l2 = (vx * vx) + (vy * vy) + (vz * vz);
        if (l2 == 0.0)
        {
            return (ax * ax) + (ay * ay) + (az * az);
        }

        double t = ((ax * vx) + (ay * vy) + (az * vz)) / l2;
        double cx = a.X + (t * vx) - p.X, cy = a.Y + (t * vy) - p.Y, cz = a.D + (t * vz) - p.D;
        return (cx * cx) + (cy * cy) + (cz * cz);
    }

    /// <summary>Point3(scale_(x), …)：mm 除以 SCALING_FACTOR 后 std::round（远离零），再回到本引擎坐标。</summary>
    private static Point2 ToPoint(Point2 origin, double x, double y) => new(origin.X + Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway(x / ScalingFactor), origin.Y + Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway(y / ScalingFactor));

    private static long ToNm(double d) => Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway(d / ScalingFactor);
}
