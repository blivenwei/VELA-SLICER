using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Text;

/// <summary>一个零件网格（本地坐标，xyz 平铺）与它在对象中的变换。</summary>
internal sealed record BambuTextSource(double[] Coordinates, int[] Triangles, Affine34 Transform);

/// <summary>生成一个 Bambu 文字零件所需的全部输入。</summary>
internal sealed class BambuTextRequest
{
    public required string Text { get; init; }

    public required FontFileWithCache Font { get; init; }

    public IReadOnlyList<FontFileWithCache> Fallbacks { get; init; } = [];

    public required FontProp Prop { get; init; }

    public float TextGap { get; init; }

    public float Thickness { get; init; } = 2f;

    public float EmbeddedDepth { get; init; }

    public BambuTextType Type { get; init; } = BambuTextType.Surface;

    /// <summary>零件（模型零件）为 true；负零件与修改器为 false〔Bambu GLGizmoText.cpp:1505〕。</summary>
    public bool IsOutside { get; init; } = true;

    /// <summary>文字坐标系在对象中（= 零件变换）。</summary>
    public Affine34 TextInObject { get; init; } = Affine34.Identity;

    /// <summary>实例变换（对象 → 世界）。</summary>
    public Affine34 ObjectInWorld { get; init; } = Affine34.Identity;

    /// <summary>环绕时被切的零件：对象的模型零件，不含文字零件〔Bambu EmbossJob.cpp:1587–1601〕。</summary>
    public IReadOnlyList<BambuTextSource> SliceParts { get; init; } = [];
}

/// <summary>
/// Bambu Studio 2.9.2.62 的文字网格〔Bambu EmbossJob.cpp：calc_project_tran 1284–1294、create_all_char_mesh 1296–1340、calc_text_lengths 1355–1362、
/// calc_position_points 1364–1411、calc_line_align_shifts 1413–1442、calc_position_points_by_lines 1444–1461、update_text_positions 1523–1559、
/// generate_text_points 1561–2069、get_sub_mesh_tran 2071–2099、get_text_mesh 2101–2148、calc_mesh_offset 2150–2168、generate_mesh_according_points 2170–2223、
/// CreateObjectTextJob 2225–2263；GLGizmoText.cpp generate_text_tran_in_world 1580–1597〕。网格在文字坐标系里（零件本地坐标）。
/// </summary>
internal static class BambuTextGeometry
{
    /// <summary>SAFE_SURFACE_OFFSET〔Bambu EmbossJob.cpp:38〕。</summary>
    internal const float SafeSurfaceOffset = 0.015f;

    /// <summary>UP_LIMIT〔Bambu SurfaceDrag.hpp:55〕。</summary>
    internal const double UpLimit = 0.9;

    /// <summary>safe_extension〔Bambu EmbossJob.cpp:40〕。</summary>
    private const double SafeExtension = 1.0;

    /// <summary>EPSILON〔libslic3r.h〕。</summary>
    private const double Epsilon = 1e-4;

    /// <summary>slic3r 的 scale_：1 mm = 1e6 整数单位。</summary>
    private const double Scaled = 1e6;

    // ---------------------------------------------------------------- 坐标系

    /// <summary>
    /// <c>generate_text_tran_in_world</c>〔Bambu GLGizmoText.cpp:1580–1597〕：Z = 法向，Y = suggest_up，X = Y × Z；"环绕+水平"且法向不是 +Z 时 Y = 世界 Z；
    /// 列归一化（generate_transform），平移 = 位置，再绕 Z 转 <paramref name="angleDeg"/>。
    /// </summary>
    internal static Affine34 TextFrameInWorld(V3 normal, V3 position, double angleDeg, BambuTextType type)
    {
        V3 z = normal.Normalized();
        V3 y = SuggestUp(z, UpLimit);
        V3 x = y.Cross(z);
        if (type == BambuTextType.SurfaceHorizontal && !(z.X == 0 && z.Y == 0 && z.Z == 1))
        {
            V3 hy = V3.UnitZ;
            V3 hx = hy.Cross(z);
            V3 hz = hx.Cross(hy);
            // 法向恰为 −Z 时 Bambu 的 X 为零向量（结果不定）：此时保留不水平的坐标系。
            if (hx.Length > 1e-12)
            {
                (x, y, z) = (hx, hy, hz);
            }
        }

        x = x.Normalized();
        y = y.Normalized();
        z = z.Normalized();
        var frame = new Affine34(x.X, y.X, z.X, position.X, x.Y, y.Y, z.Y, position.Y, x.Z, y.Z, z.Z, position.Z);
        double a = angleDeg * Math.PI / 180.0;
        double s = Math.Sin(a), c = Math.Cos(a);
        return frame.Then(new Affine34(c, -s, 0, 0, s, c, 0, 0, 0, 0, 1, 0));
    }

    /// <summary><c>suggest_up</c>〔Bambu Emboss.cpp:1889–1906〕。</summary>
    internal static V3 SuggestUp(V3 normal, double upLimit)
    {
        V3 wantedUpSide = Math.Abs(normal.Z) > upLimit ? V3.UnitY : V3.UnitZ;
        return normal.Cross(wantedUpSide).Cross(normal).Normalized();
    }

    // ---------------------------------------------------------------- 生成

    /// <summary>
    /// 物体上的文字（GenerateTextJob::process）：逐字网格 → 位置与法向（平面或沿切面轮廓）→ 逐字放置合并。结果为空时抛 <see cref="TextToolsException"/>。
    /// </summary>
    internal static EmbossMesh Generate(BambuTextRequest r)
    {
        ArgumentNullException.ThrowIfNull(r);
        BambuShapes shape = Emboss.BambuCreateShape(r.Font, r.Text, r.Prop, r.Fallbacks);
        List<EmbossMesh?> chars = CreateAllCharMesh(r, shape);
        if (chars.Count == 0)
        {
            throw new TextToolsException("Font doesn't have any shape for given text.");
        }

        List<double> lengths = TextLengths(shape.Cursors);
        List<(int First, int Last)> lines = Emboss.BambuLineRanges(shape.Shapes);
        Affine34 textWorld = r.ObjectInWorld.Then(r.TextInObject);
        Affine34 invTextNoOffset = InverseLinear(textWorld);
        V3 normalWorld = Column(textWorld, 2).Normalized();
        V3 cutPlaneDirWorld = Column(textWorld, 1).Normalized();
        var positions = new List<V3>();
        var normals = new List<V3>();
        var lineY = new List<float>();
        if (r.Type == BambuTextType.Horizontal)
        {
            positions = PositionsByLines(lengths, lines, r.TextGap, V3.UnitX, shape.AlignHorizontal);
            V3 local = ApplyLinear(invTextNoOffset, normalWorld).Normalized();
            foreach (V3 _ in positions)
            {
                normals.Add(local);
            }
        }
        else
        {
            SurfacePoints(r, shape, lengths, lines, positions, normals, lineY);
        }

        V3 cutPlaneDir = ApplyLinear(invTextNoOffset, cutPlaneDirWorld);
        var parts = new List<EmbossMesh>();
        List<EmbossMesh>? charSources = r.Type == BambuTextType.SurfaceChar ? SliceSourcesInText(r) : null;
        for (int i = 0; i < positions.Count; ++i)
        {
            Affine34 local = SubMeshTran(positions[i], normals[i], cutPlaneDir, r.EmbeddedDepth);
            float y = i < lineY.Count ? lineY[i] : 0f;
            (float ox, float oy) = MeshOffset(shape, i, y);
            EmbossMesh? sub = charSources is not null
                ? CharOnSurface(r, shape, i, ox, oy, local, charSources)
                : FlatChar(chars, i, ox, oy, local);
            if (sub is not null && sub.Triangles.Length > 0)
            {
                parts.Add(sub);
            }
        }

        EmbossMesh mesh = Merge(parts);
        if (mesh.Triangles.Length == 0)
        {
            throw new TextToolsException("Text mesh is empty.");
        }

        return mesh;
    }

    /// <summary>
    /// 只含文字的新对象〔Bambu EmbossJob.cpp:2225–2263 CreateObjectTextJob〕：逐字沿 X 排开，法向 +Z、上方 +Y，零件变换为单位阵。
    /// </summary>
    internal static EmbossMesh GenerateStandalone(BambuTextRequest r)
    {
        ArgumentNullException.ThrowIfNull(r);
        BambuShapes shape = Emboss.BambuCreateShape(r.Font, r.Text, r.Prop, r.Fallbacks);
        List<EmbossMesh?> chars = CreateAllCharMesh(r, shape);
        List<double> lengths = TextLengths(shape.Cursors);
        List<V3> positions = PositionsByLines(lengths, Emboss.BambuLineRanges(shape.Shapes), r.TextGap, V3.UnitX, shape.AlignHorizontal);
        if (chars.Count == 0 || positions.Count == 0)
        {
            throw new TextToolsException("Can't create empty object.");
        }

        var parts = new List<EmbossMesh>();
        for (int i = 0; i < positions.Count; i++)
        {
            Affine34 local = SubMeshTran(positions[i], V3.UnitZ, V3.UnitY, r.EmbeddedDepth);
            (float ox, float oy) = MeshOffset(shape, i, 0f);
            if (FlatChar(chars, i, ox, oy, local) is { Triangles.Length: > 0 } sub)
            {
                parts.Add(sub);
            }
        }

        EmbossMesh mesh = Merge(parts);
        if (mesh.Triangles.Length == 0)
        {
            throw new TextToolsException("Can't create empty object.");
        }

        return mesh;
    }

    // ---------------------------------------------------------------- 逐字网格

    /// <summary>
    /// <c>create_all_char_mesh</c>〔Bambu EmbossJob.cpp:1296–1340〕：每字一个网格，空格与换行为空网格；投影 <c>calc_project_tran</c>（1284–1294）。
    /// 字形为空的字（缺字）也占一个空位（Bambu 跳过不占位，其后各字会错位，已知差异 K9）。
    /// </summary>
    private static List<EmbossMesh?> CreateAllCharMesh(BambuTextRequest r, BambuShapes shape)
    {
        var result = new List<EmbossMesh?>(shape.Shapes.Count);
        if (shape.Shapes.Count == 0)
        {
            return result;
        }

        int[] text = Emboss.ToCodePoints(r.Text);
        bool allSpace = text.Length > 0 && Array.TrueForAll(text, c => c == ' ');
        if (allSpace)
        {
            return result;
        }

        ProjectTransform project = ProjectTran(r, shape.Scale);
        for (int i = 0; i < shape.Shapes.Count; i++)
        {
            LetterShapes s = shape.Shapes[i];
            if ((i < text.Length && text[i] == ' ') || s.Id == Emboss.EnterUnicode || s.ExPoly.Count == 0)
            {
                result.Add(null);
                continue;
            }

            result.Add(EmbossModel.Polygons2Model(ToExPolygons(s.ExPoly), project));
        }

        return result;
    }

    /// <summary><c>calc_project_tran</c>〔Bambu EmbossJob.cpp:1284–1294〕：深度 =（厚度 + 嵌入）/ scale；平移 z：零件 −0.015，否则 0.015 − 厚度。</summary>
    private static ProjectTransform ProjectTran(BambuTextRequest r, double scale)
    {
        double depth = ((double)r.Thickness + r.EmbeddedDepth) / scale;
        float offset = r.IsOutside ? -SafeSurfaceOffset : SafeSurfaceOffset - r.Thickness;
        return new ProjectTransform(new ProjectZ(depth), new Affine34(scale, 0, 0, 0, 0, scale, 0, 0, 0, 0, scale, offset));
    }

    private static List<ExPolygon> ToExPolygons(PolygonSet set)
    {
        var result = new List<ExPolygon>(set.Count);
        for (int i = 0; i < set.Count; i++)
        {
            Polygon p = set[i];
            var holes = new List<List<Point2>>(p.HoleCount);
            for (int h = 0; h < p.HoleCount; h++)
            {
                holes.Add([.. p.Hole(h)]);
            }

            result.Add(new ExPolygon([.. p.Outer], holes));
        }

        return result;
    }

    // ---------------------------------------------------------------- 排列

    /// <summary><c>calc_text_lengths</c>：半宽 = 步进 / 2。</summary>
    private static List<double> TextLengths(List<float> cursors)
    {
        var lengths = new List<double>(cursors.Count);
        foreach (float c in cursors)
        {
            lengths.Add(c / 2.0f);
        }

        return lengths;
    }

    /// <summary><c>calc_position_points</c>〔Bambu EmbossJob.cpp:1364–1411〕：以中间字为原点向两边排开。</summary>
    internal static List<V3> PositionPoints(IReadOnlyList<double> lengths, double textGap, V3 dir)
    {
        int n = lengths.Count;
        if (n == 0)
        {
            throw new TextToolsException("calc_position_points fail.");
        }

        var p = new V3[n];
        V3 d = dir.Normalized();
        if (n % 2 == 1)
        {
            p[n / 2] = V3.Zero;
            for (int i = 0; i < n / 2; ++i)
            {
                double left = lengths[(n / 2) - i - 1] + textGap + lengths[(n / 2) - i];
                if (left < 0)
                {
                    left = 0;
                }

                double right = lengths[(n / 2) + i + 1] + textGap + lengths[(n / 2) + i];
                if (right < 0)
                {
                    right = 0;
                }

                p[(n / 2) - 1 - i] = p[(n / 2) - i] - (left * d);
                p[(n / 2) + 1 + i] = p[(n / 2) + i] + (right * d);
            }
        }
        else
        {
            for (int i = 0; i < n / 2; ++i)
            {
                double left = i == 0 ? lengths[(n / 2) - i - 1] + (textGap / 2) : lengths[(n / 2) - i - 1] + textGap + lengths[(n / 2) - i];
                if (left < 0)
                {
                    left = 0;
                }

                double right = i == 0 ? lengths[(n / 2) + i] + (textGap / 2) : lengths[(n / 2) + i] + textGap + lengths[(n / 2) + i - 1];
                if (right < 0)
                {
                    right = 0;
                }

                if (i == 0)
                {
                    p[(n / 2) - 1 - i] = V3.Zero - (left * d);
                    p[(n / 2) + i] = V3.Zero + (right * d);
                    continue;
                }

                p[(n / 2) - 1 - i] = p[(n / 2) - i] - (left * d);
                p[(n / 2) + i] = p[(n / 2) + i - 1] + (right * d);
            }
        }

        return [.. p];
    }

    /// <summary><c>calc_line_align_shifts</c>〔Bambu EmbossJob.cpp:1413–1442〕：每行按实际左右边沿对齐。</summary>
    internal static List<double> LineAlignShifts(IReadOnlyList<double> lengths, List<(int First, int Last)> lines, double textGap, HorizontalAlign align)
    {
        var shifts = new List<double>(lines.Count);
        foreach ((int first, int last) in lines)
        {
            if (first >= last || last > lengths.Count)
            {
                shifts.Add(0);
                continue;
            }

            var lineLengths = new List<double>();
            for (int k = first; k < last; k++)
            {
                lineLengths.Add(lengths[k]);
            }

            List<V3> pts = PositionPoints(lineLengths, textGap, V3.UnitX);
            double left = pts[0].X - lineLengths[0], right = pts[0].X + lineLengths[0];
            for (int j = 1; j < pts.Count; ++j)
            {
                left = Math.Min(left, pts[j].X - lineLengths[j]);
                right = Math.Max(right, pts[j].X + lineLengths[j]);
            }

            shifts.Add(align switch
            {
                HorizontalAlign.Left => -left,
                HorizontalAlign.Right => -right,
                _ => -(left + right) * 0.5,
            });
        }

        return shifts;
    }

    /// <summary><c>calc_position_points_by_lines</c>〔Bambu EmbossJob.cpp:1444–1461〕。</summary>
    internal static List<V3> PositionsByLines(IReadOnlyList<double> lengths, List<(int First, int Last)> lines, double textGap, V3 dir, HorizontalAlign align)
    {
        var result = new V3[lengths.Count];
        List<double> shifts = LineAlignShifts(lengths, lines, textGap, align);
        for (int li = 0; li < lines.Count; ++li)
        {
            (int first, int last) = lines[li];
            if (first >= last || last > lengths.Count)
            {
                continue;
            }

            var lineLengths = new List<double>();
            for (int k = first; k < last; k++)
            {
                lineLengths.Add(lengths[k]);
            }

            List<V3> pts = PositionPoints(lineLengths, textGap, dir);
            V3 offset = shifts[li] * dir.Normalized();
            for (int k = 0; k < pts.Count; k++)
            {
                result[first + k] = pts[k] + offset;
            }
        }

        return [.. result];
    }

    /// <summary><c>calc_mesh_offset</c>〔Bambu EmbossJob.cpp:2150–2168〕：去掉字形里的光标与对齐位移，字以步进中点为原点；环绕时再去掉行基线。</summary>
    private static (float X, float Y) MeshOffset(BambuShapes shape, int i, float lineY)
    {
        float x = 0f;
        if (i < shape.AbsoluteCursors.Count && i < shape.AlignOffsets.Count)
        {
            x = -shape.AbsoluteCursors[i] - shape.AlignOffsets[i].X + (shape.Cursors[i] / 2f);
        }

        return (x, -lineY);
    }

    /// <summary>
    /// <c>get_sub_mesh_tran</c>〔Bambu EmbossJob.cpp:2071–2099〕：先把 Z 转到法向，再把转后的 Y 转到上方在切平面上的投影（转 π 时绕法向），平移 = 位置 − 嵌入 · 法向。
    /// </summary>
    internal static Affine34 SubMeshTran(V3 position, V3 normal, V3 textUpDir, float embeddedDepth)
    {
        double[,] r0 = FromTwoVectors(V3.UnitZ, normal);
        V3 oldDir = Mul(r0, V3.UnitY);
        V3 newDir = (textUpDir - (normal.Dot(textUpDir) * normal.Dot(normal) * normal)).Normalized();
        double[,] r1 = FromTwoVectors(oldDir, newDir);
        double phi = AngleOf(r1);
        if (Math.Abs(phi - Math.PI) < Epsilon)
        {
            r1 = AxisAngle(normal.Normalized(), phi);
        }

        double[,] m = Mul(r1, r0);
        V3 offset = position - (embeddedDepth * normal);
        return new Affine34(m[0, 0], m[0, 1], m[0, 2], offset.X, m[1, 0], m[1, 1], m[1, 2], offset.Y, m[2, 0], m[2, 1], m[2, 2], offset.Z);
    }

    /// <summary>平面的一个字：字形网格平移 <c>mesh_offset</c> 后施加放置〔Bambu EmbossJob.cpp:2101–2114〕。</summary>
    private static EmbossMesh? FlatChar(List<EmbossMesh?> chars, int i, float ox, float oy, Affine34 local)
    {
        if (i < 0 || i >= chars.Count || chars[i] is not { } mesh)
        {
            return null;
        }

        float[] v = mesh.Vertices;
        var o = new float[v.Length];
        for (int k = 0; k + 2 < v.Length; k += 3)
        {
            // TriangleMesh::translate 为 float 相加，transform 按 double 施加后截为 float
            float x = v[k] + ox, y = v[k + 1] + oy, z = v[k + 2];
            (double tx, double ty, double tz) = local.Apply(x, y, z);
            o[k] = (float)tx;
            o[k + 1] = (float)ty;
            o[k + 2] = (float)tz;
        }

        int[] t = (int[])mesh.Triangles.Clone();
        if (Determinant(local) < 0)
        {
            FlipTriangles(t);
        }

        return new EmbossMesh(o, t);
    }

    // ---------------------------------------------------------------- 环绕

    /// <summary>
    /// <c>generate_text_points</c> 的环绕部分〔Bambu EmbossJob.cpp:1561–2069〕：合成网格按每行基线所在平面切开，字沿最近的轮廓排开；法向取离位置最近的三角形、按轮廓外侧定号。
    /// </summary>
    private static void SurfacePoints(BambuTextRequest r, BambuShapes shape, List<double> lengths, List<(int First, int Last)> lines, List<V3> positions, List<V3> normals,
        List<float> lineY)
    {
        (double[] coords, int[] tris) = MergeSlice(r.SliceParts);
        if (tris.Length == 0)
        {
            throw new TextToolsException("The hit polygon is null,please try to regenerate after adjusting text position.");
        }

        // rotate_tran = 绕 X 转 −90°：(x, y, z) → (x, z, −y)；cut_tran = 文字坐标系 · rotate_tran，切片用它的逆
        var rotate = new Affine34(1, 0, 0, 0, 0, 0, 1, 0, 0, -1, 0, 0);
        Affine34 cutTran = r.TextInObject.Then(rotate);
        Affine34 sliceTrafo = ProjectTransform.Inverse(cutTran);
        List<double> alignShifts = LineAlignShifts(lengths, lines, r.TextGap, shape.AlignHorizontal);
        int n = lengths.Count;
        var pos = new V3[n];
        var lineYs = new float[n];
        var sampleOffsets = new V3[n];
        var outward = new V3[n];
        for (int i = 0; i < n; i++)
        {
            outward[i] = V3.UnitZ;
        }

        var cuts = new LineCut[lines.Count];
        for (int li = 0; li < lines.Count; li++)
        {
            (int first, int last) = lines[li];
            if (first >= last || last > n)
            {
                continue;
            }

            cuts[li] = new LineCut { Used = true, LineY = shape.FirstLineOffsetY - (li * shape.LineHeight) };
            CutBaseLine(cuts[li], coords, tris, sliceTrafo);
        }

        LineCut? anchorCut = null;
        for (int li = 0; li < lines.Count; li++)
        {
            if (cuts[li] is not { Used: true } own)
            {
                continue;
            }

            (int first, int last) = lines[li];
            float nominal = own.LineY;
            LineCut cut = own;
            if (!cut.Hit)
            {
                int nearest = -1, nearestDist = 0;
                for (int j = 0; j < cuts.Length; j++)
                {
                    if (cuts[j] is not { Used: true, Hit: true })
                    {
                        continue;
                    }

                    int dist = Math.Abs(j - li);
                    if (nearest < 0 || dist < nearestDist)
                    {
                        nearest = j;
                        nearestDist = dist;
                    }
                }

                if (nearest >= 0)
                {
                    cut = cuts[nearest]!;
                }
                else
                {
                    if (anchorCut is null)
                    {
                        anchorCut = new LineCut { Used = true, LineY = 0f };
                        CutBaseLine(anchorCut, coords, tris, sliceTrafo);
                    }

                    cut = anchorCut;
                    if (!cut.Hit)
                    {
                        throw new TextToolsException("The hit polygon is null,please try to regenerate after adjusting text position.");
                    }
                }
            }

            for (int i = first; i < last; i++)
            {
                lineYs[i] = nominal;
            }

            // 借来的轮廓抬到本行基线（切片 Z 即文字 Y）
            var local = new List<V3>(cut.Poly.Count);
            foreach (Point2 p in cut.Poly)
            {
                local.Add(new V3(p.X / Scaled, nominal, -(p.Y / Scaled)));
            }

            List<Line3> polyLines = Lines(local);
            var lineLengths = new List<double>();
            for (int k = first; k < last; k++)
            {
                lineLengths.Add(lengths[k]);
            }

            var linePoints = new V3[lineLengths.Count];
            var edgeIndices = new int[lineLengths.Count];
            PlaceLineOnPolygon(polyLines, cut.Index, new V3(0, nominal, 0), alignShifts[li], lineLengths, r.TextGap, linePoints, edgeIndices);
            for (int k = 0; k < linePoints.Length; k++)
            {
                pos[first + k] = linePoints[k];
                int e = edgeIndices[k];
                if (e >= 0 && e < polyLines.Count)
                {
                    V3 tangent = polyLines[e].Vector;
                    if (tangent.Dot(tangent) > Epsilon * Epsilon)
                    {
                        outward[first + k] = tangent.Cross(V3.UnitY).Normalized();
                    }
                }

                sampleOffsets[first + k] = new V3(0, cut.LineY - nominal, 0);
            }
        }

        // 法向：合成网格变到文字坐标系，取离采样点"面积差"最小的三角形
        Affine34 toText = ProjectTransform.Inverse(r.TextInObject);
        var tv = new V3[coords.Length / 3];
        for (int k = 0; k < tv.Length; k++)
        {
            (double x, double y, double z) = toText.Apply((float)coords[3 * k], (float)coords[(3 * k) + 1], (float)coords[(3 * k) + 2]);
            tv[k] = new V3((float)x, (float)y, (float)z);
        }

        for (int i = 0; i < n; i++)
        {
            V3 sample = pos[i] + sampleOffsets[i];
            double best = 1e9;
            V3 normal = V3.Zero;
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                V3 p0 = tv[tris[t]], p1 = tv[tris[t + 1]], p2 = tv[tris[t + 2]];
                double area = DeleteArea(sample, p0, p1, p2);
                if (best > area)
                {
                    best = area;
                    normal = (p1 - p0).Cross(p2 - p0).Normalized();
                    if (normal.Dot(outward[i]) < 0.0)
                    {
                        normal = -normal;
                    }
                }
            }

            positions.Add(pos[i]);
            normals.Add(normal);
            lineY.Add(lineYs[i]);
        }
    }

    private sealed class LineCut
    {
        public bool Used { get; init; }

        public bool Hit { get; set; }

        public List<Point2> Poly { get; set; } = [];

        public int Index { get; set; }

        public float LineY { get; init; }
    }

    /// <summary>按基线平面切开，取离锚点（切片原点）最近的轮廓〔Bambu EmbossJob.cpp:1857–1877〕。</summary>
    private static void CutBaseLine(LineCut cut, double[] coords, int[] tris, Affine34 trafo)
    {
        List<List<Point2>> polys = SlicePlane(coords, tris, trafo, cut.LineY);
        double minDistance = 1e12;
        foreach (List<Point2> poly in polys)
        {
            if (poly.Count == 0)
            {
                continue;
            }

            for (int i = 0; i < poly.Count; i++)
            {
                Point2 a = poly[i], b = poly[(i + 1) % poly.Count];
                double distance = DistanceToSegment(0, 0, a, b);
                if (distance < minDistance)
                {
                    minDistance = distance;
                    cut.Index = i;
                    cut.Poly = poly;
                }
            }
        }

        cut.Hit = cut.Poly.Count > 0;
    }

    /// <summary>
    /// <c>place_line_on_polygon</c>〔Bambu EmbossJob.cpp:1616–1819〕：锚点投到最近的边，按对齐沿曲线移动，中间字落在它上，其余按 半宽 + 字距 + 半宽 向两边沿轮廓走。
    /// </summary>
    private static void PlaceLineOnPolygon(List<Line3> lines, int index, V3 anchor, double arcShift, List<double> lengths, double gap, V3[] points, int[] indices)
    {
        int n = lengths.Count;
        V3 keyPoint = anchor;
        double minDist = 1e6;
        for (int i = 0; i < lines.Count; i++)
        {
            Line3 l = lines[i];
            V3 dir = l.Vector.Normalized();
            float proj = (float)(anchor - l.A).Dot(dir);
            V3 at = l.A + (proj * dir);
            if (proj < 0f)
            {
                at = l.A;
            }
            else if (proj > l.Length)
            {
                at = l.B;
            }

            double dist = (at - anchor).Length;
            if (minDist > dist)
            {
                minDist = dist;
                keyPoint = at;
                index = i;
            }
        }

        if (Math.Abs(arcShift) > Epsilon)
        {
            int count = lines.Count;
            double distance = arcShift;
            for (int step = 0; step < (2 * count) + 2 && Math.Abs(distance) > Epsilon; ++step)
            {
                bool forward = distance > 0.0;
                double toEnd = ((forward ? lines[index].B : lines[index].A) - keyPoint).Length;
                if (Math.Abs(distance) <= toEnd)
                {
                    keyPoint += distance * lines[index].Vector.Normalized();
                    break;
                }

                distance += forward ? -toEnd : toEnd;
                index = forward ? (index + 1) % count : (index + count - 1) % count;
                keyPoint = forward ? lines[index].A : lines[index].B;
            }
        }

        if (n % 2 == 1)
        {
            points[n / 2] = keyPoint;
            indices[n / 2] = index;
            Line3 line = lines[index];
            {
                int index1 = index;
                double leftLength = (keyPoint - line.A).Length;
                int leftNum = n / 2;
                while (leftNum > 0)
                {
                    double gapLength = lengths[leftNum] + gap + lengths[leftNum - 1];
                    if (gapLength < 0)
                    {
                        gapLength = 0;
                    }

                    while (gapLength > leftLength)
                    {
                        gapLength -= leftLength;
                        index1 = index1 == 0 ? lines.Count - 1 : index1 - 1;
                        leftLength = lines[index1].Length;
                    }

                    V3 direction = lines[index1].Vector.Normalized();
                    double distanceToA = leftLength - gapLength;
                    V3 newPos = lines[index1].A + (distanceToA * direction);
                    leftNum--;
                    points[leftNum] = newPos;
                    indices[leftNum] = index1;
                    leftLength = distanceToA;
                }
            }

            {
                int index2 = index;
                double rightLength = (line.B - keyPoint).Length;
                int rightNum = n / 2;
                while (rightNum > 0)
                {
                    double gapLength = lengths[n - rightNum] + gap + lengths[n - rightNum - 1];
                    if (gapLength < 0)
                    {
                        gapLength = 0;
                    }

                    while (gapLength > rightLength)
                    {
                        gapLength -= rightLength;
                        index2 = index2 == lines.Count - 1 ? 0 : index2 + 1;
                        rightLength = lines[index2].Length;
                    }

                    V3 direction = (lines[index2].A - lines[index2].B).Normalized();
                    double distanceToB = rightLength - gapLength;
                    V3 newPos = lines[index2].B + (distanceToB * direction);
                    points[n - rightNum] = newPos;
                    indices[n - rightNum] = index2;
                    rightLength = distanceToB;
                    rightNum--;
                }
            }
        }
        else if (n > 0)
        {
            Line3 line = lines[index];
            {
                int index1 = index;
                double leftLength = (keyPoint - line.A).Length;
                for (int i = 0; i < n / 2; ++i)
                {
                    double gapLength = i == 0 ? (gap / 2) + lengths[(n / 2) - 1 - i] : lengths[(n / 2) - i] + gap + lengths[(n / 2) - 1 - i];
                    if (gapLength < 0)
                    {
                        gapLength = 0;
                    }

                    while (gapLength > leftLength)
                    {
                        gapLength -= leftLength;
                        index1 = index1 == 0 ? lines.Count - 1 : index1 - 1;
                        leftLength = lines[index1].Length;
                    }

                    V3 direction = lines[index1].Vector.Normalized();
                    double distanceToA = leftLength - gapLength;
                    points[(n / 2) - 1 - i] = lines[index1].A + (distanceToA * direction);
                    indices[(n / 2) - 1 - i] = index1;
                    leftLength = distanceToA;
                }
            }

            {
                int index2 = index;
                double rightLength = (line.B - keyPoint).Length;
                for (int i = 0; i < n / 2; ++i)
                {
                    double gapLength = i == 0 ? (gap / 2) + lengths[(n / 2) + i] : lengths[(n / 2) + i] + gap + lengths[(n / 2) + i - 1];
                    if (gapLength < 0)
                    {
                        gapLength = 0;
                    }

                    while (gapLength > rightLength)
                    {
                        gapLength -= rightLength;
                        index2 = index2 == lines.Count - 1 ? 0 : index2 + 1;
                        rightLength = lines[index2].Length;
                    }

                    V3 direction = (lines[index2].A - lines[index2].B).Normalized();
                    double distanceToB = rightLength - gapLength;
                    points[(n / 2) + i] = lines[index2].B + (distanceToB * direction);
                    indices[(n / 2) + i] = index2;
                    rightLength = distanceToB;
                }
            }
        }
    }

    /// <summary>|s0 + s1 + s2 − s|（三角形面积差，点在三角形内时为 0）〔Bambu EmbossJob.cpp:2008–2022〕。</summary>
    private static double DeleteArea(V3 p, V3 p0, V3 p1, V3 p2)
    {
        double s = (p1 - p0).Cross(p2 - p0).Length;
        double s0 = (p0 - p).Cross(p1 - p).Length;
        double s1 = (p1 - p).Cross(p2 - p).Length;
        double s2 = (p2 - p).Cross(p0 - p).Length;
        return Math.Abs(s0 + s1 + s2 - s);
    }

    private static (double[] Coords, int[] Tris) MergeSlice(IReadOnlyList<BambuTextSource> parts)
    {
        var coords = new List<double>();
        var tris = new List<int>();
        foreach (BambuTextSource p in parts)
        {
            int baseIndex = coords.Count / 3;
            for (int k = 0; k + 2 < p.Coordinates.Length; k += 3)
            {
                // TriangleMesh::transform：float 顶点按 double 变换后存 float
                (double x, double y, double z) = p.Transform.Apply((float)p.Coordinates[k], (float)p.Coordinates[k + 1], (float)p.Coordinates[k + 2]);
                coords.Add((float)x);
                coords.Add((float)y);
                coords.Add((float)z);
            }

            bool flip = Determinant(p.Transform) < 0;
            for (int k = 0; k + 2 < p.Triangles.Length; k += 3)
            {
                tris.Add(baseIndex + p.Triangles[k]);
                tris.Add(baseIndex + (flip ? p.Triangles[k + 2] : p.Triangles[k + 1]));
                tris.Add(baseIndex + (flip ? p.Triangles[k + 1] : p.Triangles[k + 2]));
            }
        }

        return ([.. coords], [.. tris]);
    }

    /// <summary>
    /// <c>slice_mesh</c> + <c>union_</c>：网格经 <paramref name="trafo"/> 后用平面 z = <paramref name="z"/> 切开，线段按"实体在左"定向（外轮廓逆时针）、按边接成闭环，
    /// 再以非零规则求并（Clipper1 通道）。坐标为 1e6 倍整数。
    /// </summary>
    internal static List<List<Point2>> SlicePlane(double[] coords, int[] tris, Affine34 trafo, double z)
    {
        int nv = coords.Length / 3;
        var v = new V3[nv];
        for (int k = 0; k < nv; k++)
        {
            (double x, double y, double zz) = trafo.Apply(coords[3 * k], coords[(3 * k) + 1], coords[(3 * k) + 2]);
            v[k] = new V3((float)x, (float)y, (float)zz);
        }

        // 起点边 → (终点边, 起点坐标)
        var next = new Dictionary<long, (long End, V3 Start)>();
        var order = new List<long>();
        for (int t = 0; t + 2 < tris.Length; t += 3)
        {
            int[] idx = [tris[t], tris[t + 1], tris[t + 2]];
            var cross = new List<(long Key, V3 P)>(2);
            for (int e = 0; e < 3; e++)
            {
                int a = idx[e], b = idx[(e + 1) % 3];
                bool aa = v[a].Z > z, ba = v[b].Z > z;
                if (aa == ba)
                {
                    continue;
                }

                double f = (z - v[a].Z) / (v[b].Z - v[a].Z);
                V3 p = v[a] + (f * (v[b] - v[a]));
                cross.Add((EdgeKey(a, b), p));
            }

            if (cross.Count != 2)
            {
                continue;
            }

            V3 n = (v[idx[1]] - v[idx[0]]).Cross(v[idx[2]] - v[idx[0]]);
            V3 d = new(-n.Y, n.X, 0); // ez × n
            (long k0, V3 p0) = cross[0];
            (long k1, V3 p1) = cross[1];
            if ((p1 - p0).Dot(d) < 0)
            {
                (k0, p0, k1, p1) = (k1, p1, k0, p0);
            }

            if (next.TryAdd(k0, (k1, p0)))
            {
                order.Add(k0);
            }
        }

        var rings = new List<List<Point2>>();
        var used = new HashSet<long>();
        foreach (long start in order)
        {
            if (used.Contains(start))
            {
                continue;
            }

            var ring = new List<Point2>();
            long cur = start;
            bool closed = false;
            while (next.TryGetValue(cur, out (long End, V3 Start) seg) && used.Add(cur))
            {
                ring.Add(new Point2((long)Emboss.RoundHalfAway(seg.Start.X * Scaled), (long)Emboss.RoundHalfAway(seg.Start.Y * Scaled)));
                cur = seg.End;
                if (cur == start)
                {
                    closed = true;
                    break;
                }
            }

            if (closed && ring.Count >= 3)
            {
                rings.Add(ring);
            }
        }

        var result = new List<List<Point2>>();
        foreach (ExPolygon ex in EmbossClipper.UnionEx(rings, C1.PolyFillType.pftNonZero))
        {
            result.Add(ex.Contour);
            result.AddRange(ex.Holes);
        }

        return result;
    }

    private static long EdgeKey(int a, int b) => a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;

    private static double DistanceToSegment(double px, double py, Point2 a, Point2 b)
    {
        double ax = a.X, ay = a.Y, bx = b.X, by = b.Y;
        double dx = bx - ax, dy = by - ay;
        double l2 = (dx * dx) + (dy * dy);
        if (l2 == 0)
        {
            return Math.Sqrt(((px - ax) * (px - ax)) + ((py - ay) * (py - ay)));
        }

        double t = (((px - ax) * dx) + ((py - ay) * dy)) / l2;
        if (t <= 0)
        {
            return Math.Sqrt(((px - ax) * (px - ax)) + ((py - ay) * (py - ay)));
        }

        if (t >= 1)
        {
            return Math.Sqrt(((px - bx) * (px - bx)) + ((py - by) * (py - by)));
        }

        double qx = ax + (t * dx), qy = ay + (t * dy);
        return Math.Sqrt(((px - qx) * (px - qx)) + ((py - qy) * (py - qy)));
    }

    // ---------------------------------------------------------------- 按字符投影

    /// <summary>对象的模型零件合成网格变到文字坐标系（float，左手翻转三角形）。</summary>
    private static List<EmbossMesh> SliceSourcesInText(BambuTextRequest r)
    {
        Affine34 toText = ProjectTransform.Inverse(r.TextInObject);
        var result = new List<EmbossMesh>();
        foreach (BambuTextSource p in r.SliceParts)
        {
            Affine34 m = toText.Then(p.Transform);
            var f = new float[p.Coordinates.Length];
            for (int k = 0; k + 2 < f.Length; k += 3)
            {
                (double x, double y, double z) = m.Apply((float)p.Coordinates[k], (float)p.Coordinates[k + 1], (float)p.Coordinates[k + 2]);
                f[k] = (float)x;
                f[k + 1] = (float)y;
                f[k + 2] = (float)z;
            }

            int[] t = (int[])p.Triangles.Clone();
            if (Determinant(m) < 0)
            {
                FlipTriangles(t);
            }

            result.Add(new EmbossMesh(f, t));
        }

        return result;
    }

    /// <summary>
    /// 一个字投到表面〔Bambu EmbossJob.cpp:2116–2148 get_text_mesh；866–960 cut_surface_to_its〕：字形平移 mesh_offset / scale 后，在字的放置坐标系里取关心区域、按其 z 范围 ± 1
    /// 正投影切出表面，前移后沿 z 拉伸（深度 = 厚度 + 嵌入），再变回文字坐标系。切不到时为空。
    /// </summary>
    private static EmbossMesh? CharOnSurface(BambuTextRequest r, BambuShapes shape, int i, float ox, float oy, Affine34 local, List<EmbossMesh> textSources)
    {
        if (i >= shape.Shapes.Count || shape.Shapes[i].ExPoly.Count == 0)
        {
            return null;
        }

        int[] text = Emboss.ToCodePoints(r.Text);
        if (i < text.Length && text[i] == ' ')
        {
            return null;
        }

        double scale = shape.Scale;
        long dx = (long)Emboss.RoundHalfAway(ox / scale), dy = (long)Emboss.RoundHalfAway(oy / scale);
        List<ExPolygon> glyph = ToExPolygons(shape.Shapes[i].ExPoly);
        foreach (ExPolygon e in glyph)
        {
            Shift(e.Contour, dx, dy);
            foreach (List<Point2> h in e.Holes)
            {
                Shift(h, dx, dy);
            }
        }

        // 源网格（文字坐标系）变到字的放置坐标系
        Affine34 toGlyph = ProjectTransform.Inverse(local);
        (Point2 bbMin, Point2 bbMax) = SurfaceCutter.GetExtents(glyph);
        var aoiProjection = OrthoProjectFor(scale, 0, 1);
        var models = new List<EmbossMesh>();
        float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
        foreach (EmbossMesh src in textSources)
        {
            var f = new float[src.Vertices.Length];
            for (int k = 0; k + 2 < f.Length; k += 3)
            {
                (double x, double y, double z) = toGlyph.Apply(src.Vertices[k], src.Vertices[k + 1], src.Vertices[k + 2]);
                f[k] = (float)x;
                f[k + 1] = (float)y;
                f[k + 2] = (float)z;
            }

            int[] t = (int[])src.Triangles.Clone();
            if (Determinant(toGlyph) < 0)
            {
                FlipTriangles(t);
            }

            EmbossMesh aoi = SurfaceCutter.ItsCutAoI(new EmbossMesh(f, t), bbMin, bbMax, aoiProjection);
            if (aoi.Triangles.Length == 0)
            {
                continue;
            }

            for (int k = 2; k < aoi.Vertices.Length; k += 3)
            {
                minZ = Math.Min(minZ, aoi.Vertices[k]);
                maxZ = Math.Max(maxZ, aoi.Vertices[k]);
            }

            models.Add(aoi);
        }

        if (models.Count == 0)
        {
            return null;
        }

        if (!Mesh.Boolean.NativeMcut.Available)
        {
            throw new TextToolsException("Projecting text onto a surface is not available in this engine");
        }

        OrthoProject projection = OrthoProjectFor(scale, minZ, maxZ);
        float ratio = (float)((-minZ + SafeExtension) / (maxZ - minZ + (2 * SafeExtension)));
        SurfaceCut cut = SurfaceCutter.CutSurface(glyph, models, projection, ratio);
        if (cut.IsEmpty)
        {
            return null;
        }

        double depth = (double)r.Thickness + r.EmbeddedDepth;
        double front = r.IsOutside ? depth : SafeSurfaceOffset, back = -(r.IsOutside ? SafeSurfaceOffset : depth);
        float[] cv = cut.Vertices;
        for (int k = 2; k < cv.Length; k += 3)
        {
            cv[k] = (float)(cv[k] + front);
        }

        EmbossMesh solid = SurfaceCutter.Cut2Model(cut, new OrthoProject3d(new Vec3d(0, 0, back - front)));

        // its_transform(glyph_its, modify)：回到文字坐标系
        var o = new float[solid.Vertices.Length];
        for (int k = 0; k + 2 < o.Length; k += 3)
        {
            (double x, double y, double z) = local.Apply(solid.Vertices[k], solid.Vertices[k + 1], solid.Vertices[k + 2]);
            o[k] = (float)x;
            o[k + 1] = (float)y;
            o[k + 2] = (float)z;
        }

        return new EmbossMesh(o, solid.Triangles);
    }

    /// <summary><c>create_projection_for_cut</c>〔Bambu EmbossJob.cpp:836–856〕（变换为单位阵）：z 范围各外扩 1 mm，正面在 min_z，方向 +z。</summary>
    private static OrthoProject OrthoProjectFor(double scale, double minZ, double maxZ)
    {
        double lo = minZ - SafeExtension, hi = maxZ + SafeExtension;
        return new OrthoProject(new Affine34(scale, 0, 0, 0, 0, scale, 0, 0, 0, 0, scale, lo), new Vec3d(0, 0, hi - lo));
    }

    private static void Shift(List<Point2> ring, long dx, long dy)
    {
        for (int k = 0; k < ring.Count; k++)
        {
            ring[k] = new Point2(ring[k].X + dx, ring[k].Y + dy);
        }
    }

    // ---------------------------------------------------------------- 小工具

    private static EmbossMesh Merge(List<EmbossMesh> parts)
    {
        int nv = 0, nt = 0;
        foreach (EmbossMesh p in parts)
        {
            nv += p.Vertices.Length;
            nt += p.Triangles.Length;
        }

        var v = new float[nv];
        var t = new int[nt];
        int ov = 0, ot = 0;
        foreach (EmbossMesh p in parts)
        {
            Array.Copy(p.Vertices, 0, v, ov, p.Vertices.Length);
            int baseIndex = ov / 3;
            for (int k = 0; k < p.Triangles.Length; k++)
            {
                t[ot + k] = p.Triangles[k] + baseIndex;
            }

            ov += p.Vertices.Length;
            ot += p.Triangles.Length;
        }

        return new EmbossMesh(v, t);
    }

    private static void FlipTriangles(int[] t)
    {
        for (int k = 0; k + 2 < t.Length; k += 3)
        {
            (t[k + 1], t[k + 2]) = (t[k + 2], t[k + 1]);
        }
    }

    internal static double Determinant(Affine34 m) =>
        (m.A00 * ((m.A11 * m.A22) - (m.A12 * m.A21))) - (m.A01 * ((m.A10 * m.A22) - (m.A12 * m.A20))) + (m.A02 * ((m.A10 * m.A21) - (m.A11 * m.A20)));

    internal static V3 Column(Affine34 m, int c) => c switch
    {
        0 => new V3(m.A00, m.A10, m.A20),
        1 => new V3(m.A01, m.A11, m.A21),
        2 => new V3(m.A02, m.A12, m.A22),
        _ => new V3(m.A03, m.A13, m.A23),
    };

    internal static V3 ApplyLinear(Affine34 m, V3 v) => new(
        (m.A00 * v.X) + (m.A01 * v.Y) + (m.A02 * v.Z),
        (m.A10 * v.X) + (m.A11 * v.Y) + (m.A12 * v.Z),
        (m.A20 * v.X) + (m.A21 * v.Y) + (m.A22 * v.Z));

    /// <summary>线性部分之逆（平移为 0）。</summary>
    internal static Affine34 InverseLinear(Affine34 m)
    {
        Affine34 inv = ProjectTransform.Inverse(m with { A03 = 0, A13 = 0, A23 = 0 });
        return inv with { A03 = 0, A13 = 0, A23 = 0 };
    }

    private static List<Line3> Lines(List<V3> points)
    {
        var lines = new List<Line3>(points.Count);
        if (points.Count > 2)
        {
            for (int i = 0; i < points.Count - 1; ++i)
            {
                lines.Add(new Line3(points[i], points[i + 1]));
            }

            lines.Add(new Line3(points[^1], points[0]));
        }

        return lines;
    }

    private readonly record struct Line3(V3 A, V3 B)
    {
        public V3 Vector => B - A;

        public double Length => Vector.Length;
    }

    /// <summary>Eigen <c>Quaterniond::setFromTwoVectors(a, b).toRotationMatrix()</c>；反向时轴取与 a 垂直的一个方向（Eigen 取 SVD 零空间，方向不定）。</summary>
    private static double[,] FromTwoVectors(V3 a, V3 b)
    {
        V3 v0 = a.Normalized(), v1 = b.Normalized();
        double c = v1.Dot(v0);
        double qx, qy, qz, qw;
        if (c < -1 + 1e-12)
        {
            c = Math.Max(c, -1);
            V3 axis = Math.Abs(v0.X) < 0.9 ? V3.UnitX.Cross(v0).Normalized() : V3.UnitY.Cross(v0).Normalized();
            double w2 = (1 + c) * 0.5;
            qw = Math.Sqrt(w2);
            double s1 = Math.Sqrt(1 - w2);
            (qx, qy, qz) = (axis.X * s1, axis.Y * s1, axis.Z * s1);
        }
        else
        {
            V3 axis = v0.Cross(v1);
            double s = Math.Sqrt((1 + c) * 2);
            double invs = 1 / s;
            (qx, qy, qz, qw) = (axis.X * invs, axis.Y * invs, axis.Z * invs, s * 0.5);
        }

        double tx = 2 * qx, ty = 2 * qy, tz = 2 * qz;
        double twx = tx * qw, twy = ty * qw, twz = tz * qw;
        double txx = tx * qx, txy = ty * qx, txz = tz * qx;
        double tyy = ty * qy, tyz = tz * qy, tzz = tz * qz;
        return new double[,]
        {
            { 1 - (tyy + tzz), txy - twz, txz + twy },
            { txy + twz, 1 - (txx + tzz), tyz - twx },
            { txz - twy, tyz + twx, 1 - (txx + tyy) },
        };
    }

    /// <summary>旋转矩阵的转角（AngleAxis）。</summary>
    private static double AngleOf(double[,] m)
    {
        double c = (m[0, 0] + m[1, 1] + m[2, 2] - 1) / 2;
        return Math.Acos(Math.Clamp(c, -1, 1));
    }

    private static double[,] AxisAngle(V3 axis, double angle)
    {
        double c = Math.Cos(angle), s = Math.Sin(angle), t = 1 - c;
        double x = axis.X, y = axis.Y, z = axis.Z;
        return new double[,]
        {
            { (t * x * x) + c, (t * x * y) - (s * z), (t * x * z) + (s * y) },
            { (t * x * y) + (s * z), (t * y * y) + c, (t * y * z) - (s * x) },
            { (t * x * z) - (s * y), (t * y * z) + (s * x), (t * z * z) + c },
        };
    }

    private static double[,] Mul(double[,] a, double[,] b)
    {
        var r = new double[3, 3];
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
            {
                r[i, j] = (a[i, 0] * b[0, j]) + (a[i, 1] * b[1, j]) + (a[i, 2] * b[2, j]);
            }
        }

        return r;
    }

    private static V3 Mul(double[,] a, V3 v) => new(
        (a[0, 0] * v.X) + (a[0, 1] * v.Y) + (a[0, 2] * v.Z),
        (a[1, 0] * v.X) + (a[1, 1] * v.Y) + (a[1, 2] * v.Z),
        (a[2, 0] * v.X) + (a[2, 1] * v.Y) + (a[2, 2] * v.Z));
}

/// <summary>双精度三维向量（文字几何用）。</summary>
internal readonly record struct V3(double X, double Y, double Z)
{
    public static V3 Zero => default;

    public static V3 UnitX => new(1, 0, 0);

    public static V3 UnitY => new(0, 1, 0);

    public static V3 UnitZ => new(0, 0, 1);

    public double Length => Math.Sqrt((X * X) + (Y * Y) + (Z * Z));

    public V3 Normalized()
    {
        double l = Length;
        return l > 0 ? new V3(X / l, Y / l, Z / l) : this;
    }

    public double Dot(V3 b) => (X * b.X) + (Y * b.Y) + (Z * b.Z);

    public V3 Cross(V3 b) => new((Y * b.Z) - (Z * b.Y), (Z * b.X) - (X * b.Z), (X * b.Y) - (Y * b.X));

    public static V3 operator +(V3 a, V3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    public static V3 operator -(V3 a, V3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    public static V3 operator -(V3 a) => new(-a.X, -a.Y, -a.Z);

    public static V3 operator *(double s, V3 a) => new(s * a.X, s * a.Y, s * a.Z);
}
