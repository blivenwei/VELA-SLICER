using System;
using System.Collections.Generic;
using System.Globalization;
using LibTessDotNet.Double;
using SlicerNet.Core.Geo.Region.Clipper;
using SlicerNet.Core.Mdl.ThreeMf;
using SlicerNet.Core.Mdl.Wavefront;
using SlicerNet.Core.Mdl.Zip;
using SlicerNet.Core.Mesh;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Mdl.Svg;

/// <summary>SVG 导入〔Lix 3bd21e04：Format/svg.cpp〕。采样、去重、闭合、描边偏置、成面逐条照原版；成体不用 OCCT：轮廓沿 z 拉伸 10 mm，侧面每小段一个四边形，上下两面约束三角化。1 物体（名为空，同原版）、每个图形
/// 1 个零件。</summary>
internal static class SvgImporter
{
    private const long NmPerUnit = 1_000_000;

    private const int InterpolationPrecision = 10;

    private const double SamePointTolerance = 0.001;

    private const double ScaleSize = 1e6;

    /// <summary>描边图形点与线宽的绝对值上限 mm：×1e6 后远在 Clipper1 整数范围（约 4.6e18）之内，偏置不溢出。</summary>
    private const double StrokeRangeMm = 1e9;

    private const float PrismHeight = 10f;

    private readonly record struct Segment(double X0, double Y0, double X1, double Y1);

    public static Scene Import(IPackageSource source, string displayName, ImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(displayName);
        ArgumentNullException.ThrowIfNull(options);
        if (!NativeSvg.Available)
        {
            throw new ImportException(MdlCodes.SvgNative, "the native SVG parser (snsvg, DEP-021) is not available in this build");
        }

        // 原版整份读入后解析；本库先判模型大小上限再整份读入（同 AMF / DRC）。
        if (source.Length > options.Zip.ModelPartBytes || source.Length > Array.MaxLength - 1)
        {
            throw new ImportException(MdlCodes.LimitModelSize, string.Create(CultureInfo.InvariantCulture, $"SVG file size limit {Math.Min(options.Zip.ModelPartBytes, Array.MaxLength - 1)} bytes exceeded: the file has {source.Length} bytes"));
        }

        var data = new byte[source.Length];
        source.ReadExactly(0, data);
        int rc = NativeSvg.Parse(data, out List<NativeSvg.Shape> shapes);
        if (rc != NativeSvg.Ok)
        {
            throw new ImportException(MdlCodes.SvgParse, rc == NativeSvg.NoShapes ? "could not parse imported svg data" : "could not open svg");
        }

        // nanosvg 对溢出的数值（如 width="1e40"）照常返回成功，点或线宽为 Inf / NaN；原版不检查（之后的行为未定义），本库在成体之前拒绝（同 DRC / STL）。
        // 不填充的图形还要经 ×1e6 整数化与 Clipper1 偏置，绝对值超过 StrokeRangeMm 的点或线宽一并拒绝（远超任何打印床，摆放也会拒绝）。
        for (int s = 0; s < shapes.Count; s++)
        {
            NativeSvg.Shape shape = shapes[s];
            bool ok = shape.Filled || (float.IsFinite(shape.StrokeWidth) && Math.Abs(shape.StrokeWidth) <= StrokeRangeMm); // 线宽只用于不填充的图形
            for (int p = 0; ok && p < shape.Paths.Count; p++)
            {
                foreach (float v in shape.Paths[p])
                {
                    if (!float.IsFinite(v) || (!shape.Filled && Math.Abs(v) > StrokeRangeMm))
                    {
                        ok = false;
                        break;
                    }
                }
            }

            if (!ok)
            {
                throw new ImportException(MdlCodes.NumNonFinite, string.Create(CultureInfo.InvariantCulture, $"SVG shape {s + 1} has a coordinate or stroke width that is not finite or, for a stroked shape, exceeds {StrokeRangeMm:R} mm"));
            }
        }

        var parts = new List<Part>();
        long triangles = 0;
        int nameIndex = 1;
        foreach (NativeSvg.Shape shape in shapes)
        {
            List<List<Segment>> profiles = Profiles(shape);
            if (!shape.Filled)
            {
                profiles = Stroke(profiles, shape.StrokeWidth);
            }

            if (profiles.Count == 0)
            {
                continue;
            }

            // 原版先给有轮廓的图形编号，再在三角形为 0 时不加零件〔svg.cpp〕。
            string name = "part_" + nameIndex.ToString(CultureInfo.InvariantCulture);
            nameIndex++;

            // 成体之前先按侧面三角形数（每小段 2 个）判上限，免得超大图形先分配网格（上下两面另随点数线性增长，成体后再判一次）。
            long sides = 0;
            foreach (List<Segment> profile in profiles)
            {
                sides += 2L * profile.Count;
            }

            if (triangles + sides > options.MaxTriangles)
            {
                throw new ImportException(MdlCodes.LimitExpandTriangles, string.Create(CultureInfo.InvariantCulture, $"triangle count limit {options.MaxTriangles} exceeded by the SVG extrusion"));
            }

            (double[] coordinates, int[] tris) = Prism(profiles);
            if (tris.Length == 0)
            {
                continue;
            }

            triangles += tris.Length / 3;
            if (triangles > options.MaxTriangles)
            {
                throw new ImportException(MdlCodes.LimitExpandTriangles, string.Create(CultureInfo.InvariantCulture, $"triangle count limit {options.MaxTriangles} exceeded by the SVG extrusion"));
            }

            if (parts.Count + 1 > options.MaxParts)
            {
                throw new ImportException(MdlCodes.LimitExpandParts, string.Create(CultureInfo.InvariantCulture, $"part count limit {options.MaxParts} exceeded by the SVG shapes"));
            }

            ObjImporter.OrientPositive(coordinates, tris);
            string id = (parts.Count + 1).ToString(CultureInfo.InvariantCulture);
            var mesh = new MeshSource(coordinates, tris, NmPerUnit, string.Empty, "1", SourcePrecision.Binary32);
            parts.Add(new Part(id, name, PartKind.Printable, string.Empty, mesh, TriangleSubset.All, null, []));
        }

        if (parts.Count == 0)
        {
            throw new ImportException(MdlCodes.FmtEmpty, "SVG has no shape that could be extruded");
        }

        var report = new ImportReport();
        var instance = new Instance(0, AffineRaw.Identity, true);

        // 物体名为空：原版 load_svg 不设名字〔svg.cpp〕。
        var obj = new ModelObject("1", string.Empty, parts, [instance], []);
        var plateSettings = new Dictionary<int, IReadOnlyList<KeyValuePair<string, string>>> { [1] = [] };
        var features = new ModelFeatures(false, false, false, false, false, false, false, false, false, false, [], meshFileInput: true);
        return new Scene(ProjectStyle.Core, [obj], [new Plate(1, [(0, 0)]) { Synthesized = true }], report, features, plateSettings, sourceFormat: SourceFormat.Svg);
    }

    /// <summary>
    /// 一个图形的轮廓小段〔svg.cpp〕：每段三次贝塞尔取 10 个点（单精度插值与参数累加，Y 取反），相邻段首尾强制相等；
    /// 段内相邻两点三分量差都小于 0.001 时略去该小段；填充的图形把最后一小段终点改为首点。
    /// </summary>
    private static List<List<Segment>> Profiles(NativeSvg.Shape shape)
    {
        float step = 1.0f / (InterpolationPrecision - 1);
        var result = new List<List<Segment>>();
        foreach (float[] pts in shape.Paths)
        {
            int npts = pts.Length / 2;
            var curves = new List<(float X, float Y)[]>();
            for (int i = 0; i < npts - 1; i += 3)
            {
                if ((2 * i) + 7 >= pts.Length)
                {
                    break; // nanosvg 总给 1 + 3k 个点；原版此处会越界读，不可达
                }

                int p = 2 * i;
                float a = 0.0f;
                var curve = new (float X, float Y)[InterpolationPrecision];
                for (int v = 0; v < InterpolationPrecision; v++)
                {
                    (float x, float y) = Cubic(pts, p, a);
                    curve[v] = (x, -y);
                    a += step;
                }

                curves.Add(curve);
                if (curves.Count > 1)
                {
                    curves[^2][^1] = curves[^1][0];
                }
            }

            var segments = new List<Segment>();
            foreach ((float X, float Y)[] curve in curves)
            {
                for (int j = 0; j + 1 < curve.Length; j++)
                {
                    double x0 = curve[j].X, y0 = curve[j].Y, x1 = curve[j + 1].X, y1 = curve[j + 1].Y;
                    if (Math.Abs(x0 - x1) < SamePointTolerance && Math.Abs(y0 - y1) < SamePointTolerance)
                    {
                        continue;
                    }

                    segments.Add(new Segment(x0, y0, x1, y1));
                }
            }

            if (segments.Count == 0)
            {
                continue;
            }

            if (shape.Filled)
            {
                Segment last = segments[^1];
                segments[^1] = last with { X1 = segments[0].X0, Y1 = segments[0].Y0 };
            }

            result.Add(segments);
        }

        return result;
    }

    private static (float X, float Y) Cubic(float[] pts, int p, float u)
    {
        (float q0x, float q0y) = Lerp(pts[p], pts[p + 1], pts[p + 2], pts[p + 3], u);
        (float q1x, float q1y) = Lerp(pts[p + 2], pts[p + 3], pts[p + 4], pts[p + 5], u);
        (float q2x, float q2y) = Lerp(pts[p + 4], pts[p + 5], pts[p + 6], pts[p + 7], u);
        (float r0x, float r0y) = Lerp(q0x, q0y, q1x, q1y, u);
        (float r1x, float r1y) = Lerp(q1x, q1y, q2x, q2y, u);
        return Lerp(r0x, r0y, r1x, r1y, u);
    }

    private static (float X, float Y) Lerp(float ax, float ay, float bx, float by, float t)
    {
        float s = 1.0f - t;
        return ((s * ax) + (t * bx), (s * ay) + (t * by));
    }

    /// <summary>
    /// 不填充的图形按描边轮廓〔svg.cpp〕：每条路径的各小段起点加最后终点 ×1e6 截尾为整数；首点 = 末点按闭合线，否则开放方头；
    /// 各建一个缺省 <c>ClipperOffset</c>（斜接）以 strokeWidth × 1e6 / 2 偏置；最后一条路径是开放的时整体求并（NonZero）。结果 ÷1e6 回到毫米。
    /// </summary>
    private static List<List<Segment>> Stroke(List<List<Segment>> profiles, float strokeWidthMm)
    {
        float strokeWidth = (float)(strokeWidthMm * ScaleSize); // float × double 后存回 float〔svg.cpp〕
        var polygons = new List<List<C1.IntPoint>>();
        bool closePolygon = false;
        foreach (List<Segment> profile in profiles)
        {
            var path = new List<C1.IntPoint>(profile.Count + 1);
            foreach (Segment s in profile)
            {
                path.Add(new C1.IntPoint((long)(s.X0 * ScaleSize), (long)(s.Y0 * ScaleSize)));
            }

            path.Add(new C1.IntPoint((long)(profile[^1].X1 * ScaleSize), (long)(profile[^1].Y1 * ScaleSize)));
            closePolygon = path[0].X == path[^1].X && path[0].Y == path[^1].Y;
            C1.EndType end = closePolygon ? C1.EndType.etClosedLine : C1.EndType.etOpenSquare;
            polygons.AddRange(Clipper1Ops.ClipperOffsetDefault(path, strokeWidth / 2, C1.JoinType.jtMiter, end));
        }

        if (!closePolygon)
        {
            polygons = Clipper1Ops.Union(polygons);
        }

        var result = new List<List<Segment>>(polygons.Count);
        foreach (List<C1.IntPoint> polygon in polygons)
        {
            if (polygon.Count == 0)
            {
                continue;
            }

            var segments = new List<Segment>(polygon.Count);
            for (int i = 0; i + 1 < polygon.Count; i++)
            {
                segments.Add(new Segment(polygon[i].X / ScaleSize, polygon[i].Y / ScaleSize, polygon[i + 1].X / ScaleSize, polygon[i + 1].Y / ScaleSize));
            }

            segments.Add(new Segment(polygon[^1].X / ScaleSize, polygon[^1].Y / ScaleSize, polygon[0].X / ScaleSize, polygon[0].Y / ScaleSize));
            result.Add(segments);
        }

        return result;
    }

    private static double ProfileArea(List<Segment> profile)
    {
        double minX = 0;
        foreach (Segment s in profile)
        {
            if (s.X0 < minX)
            {
                minX = s.X0;
            }
        }

        double area = 0;
        foreach (Segment s in profile)
        {
            area += (s.X1 + s.X0 - (2 * minX)) * (s.Y1 - s.Y0) / 2;
        }

        return Math.Abs(area);
    }

    /// <summary>成体（原版 OCCT 棱柱 + BRepMesh）：面积最大的轮廓为外边界〔svg.cpp，严格大于才换〕，其余为孔。侧面每小段一个竖直四边形；上下两面按正绕数约束三角化（外边界逆时针，孔保留原相对方向）。顶点按坐标共享。</summary>
    private static (double[] Coordinates, int[] Triangles) Prism(List<List<Segment>> profiles)
    {
        int outer = 0;
        double maxArea = 0;
        for (int i = 0; i < profiles.Count; i++)
        {
            double area = ProfileArea(profiles[i]);
            if (area > maxArea)
            {
                maxArea = area;
                outer = i;
            }
        }

        var rings = new List<(float X, float Y)[]>(profiles.Count);
        for (int i = 0; i < profiles.Count; i++)
        {
            List<Segment> profile = profiles[i];
            var ring = new (float X, float Y)[profile.Count];
            for (int k = 0; k < profile.Count; k++)
            {
                ring[k] = ((float)profile[k].X0, (float)profile[k].Y0);
            }

            rings.Add(ring);
        }

        // 原版 MakeFace 以外边界定面法向，孔环照路径原方向加入、不改向〔svg.cpp〕：与外边界反向的环才成孔；
        // 同向的环使 OCCT 面无效、封口三角化残缺，原版切片结果是该环不成孔（实测：洞内印稀疏填充，无内墙）。
        // 这里在外边界顺时针时把全部环一起反向（保留相对方向），再丢掉与外边界同向的环。
        if (SignedArea(rings[outer]) < 0)
        {
            foreach ((float X, float Y)[] ring in rings)
            {
                Array.Reverse(ring);
            }
        }

        (float X, float Y)[] outerRing = rings[outer];
        rings.RemoveAll(r => !ReferenceEquals(r, outerRing) && SignedArea(r) > 0);

        var builder = new MeshBuilder();
        foreach ((float X, float Y)[] ring in rings)
        {
            for (int k = 0; k < ring.Length; k++)
            {
                (float ax, float ay) = ring[k];
                (float bx, float by) = ring[(k + 1) % ring.Length];
                if (ax == bx && ay == by)
                {
                    continue;
                }

                int a0 = builder.Vertex(ax, ay, 0), b0 = builder.Vertex(bx, by, 0);
                int b1 = builder.Vertex(bx, by, PrismHeight), a1 = builder.Vertex(ax, ay, PrismHeight);
                builder.Triangle(a0, b0, b1);
                builder.Triangle(a0, b1, a1);
            }
        }

        var tess = new Tess();
        foreach ((float X, float Y)[] ring in rings)
        {
            var verts = new ContourVertex[ring.Length];
            for (int k = 0; k < ring.Length; k++)
            {
                verts[k].Position = new Vec3(ring[k].X, ring[k].Y, 0.0);
            }

            tess.AddContour(verts, ContourOrientation.Original);
        }

        tess.Tessellate(WindingRule.Positive, ElementType.Polygons, 3, null, new Vec3(0, 0, 1));
        ContourVertex[] outVerts = tess.Vertices;
        int[] elems = tess.Elements;
        for (int e = 0; e < tess.ElementCount; e++)
        {
            (float X, float Y) p = At(outVerts[elems[3 * e]]);
            (float X, float Y) q = At(outVerts[elems[(3 * e) + 1]]);
            (float X, float Y) r = At(outVerts[elems[(3 * e) + 2]]);
            bool up = ((q.X - p.X) * (double)(r.Y - p.Y)) - ((q.Y - p.Y) * (double)(r.X - p.X)) > 0;
            if (!up)
            {
                (q, r) = (r, q);
            }

            // 底面朝下（逆序），顶面朝上。
            builder.Triangle(builder.Vertex(p.X, p.Y, 0), builder.Vertex(r.X, r.Y, 0), builder.Vertex(q.X, q.Y, 0));
            builder.Triangle(builder.Vertex(p.X, p.Y, PrismHeight), builder.Vertex(q.X, q.Y, PrismHeight), builder.Vertex(r.X, r.Y, PrismHeight));
        }

        return builder.Finish();
    }

    private static (float X, float Y) At(ContourVertex v) => ((float)v.Position.X, (float)v.Position.Y);

    private static double SignedArea((float X, float Y)[] ring)
    {
        double a = 0;
        for (int k = 0; k < ring.Length; k++)
        {
            (float X, float Y) p = ring[k], q = ring[(k + 1) % ring.Length];
            a += ((double)p.X * q.Y) - ((double)q.X * p.Y);
        }

        return a / 2;
    }

    /// <summary>按 binary32 坐标共享顶点的网格累积（字典只作查找，不遍历定序）。</summary>
    private sealed class MeshBuilder
    {
        private readonly Dictionary<(float X, float Y, float Z), int> index = [];
        private readonly List<double> coordinates = [];
        private readonly List<int> triangles = [];

        public int Vertex(float x, float y, float z)
        {
            if (!index.TryGetValue((x, y, z), out int v))
            {
                v = index.Count;
                index.Add((x, y, z), v);
                coordinates.Add(x);
                coordinates.Add(y);
                coordinates.Add(z);
            }

            return v;
        }

        public void Triangle(int a, int b, int c)
        {
            if (a == b || b == c || a == c)
            {
                return;
            }

            triangles.Add(a);
            triangles.Add(b);
            triangles.Add(c);
        }

        public (double[] Coordinates, int[] Triangles) Finish() => (coordinates.ToArray(), triangles.ToArray());
    }
}
