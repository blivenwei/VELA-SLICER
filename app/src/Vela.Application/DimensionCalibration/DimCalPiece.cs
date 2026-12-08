using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;

namespace Vela.Application.DimensionCalibration;

public sealed record DimCalMesh(double[] Vertices, int[] Triangles)
{
    public (double MinX, double MinY, double MaxX, double MaxY) Bounds()
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (var i = 0; i + 2 < Vertices.Length; i += 3)
        {
            minX = Math.Min(minX, Vertices[i]); maxX = Math.Max(maxX, Vertices[i]);
            minY = Math.Min(minY, Vertices[i + 1]); maxY = Math.Max(maxY, Vertices[i + 1]);
        }
        return (minX, minY, maxX, maxY);
    }

    public DimCalMesh Moved(double dx, double dy) =>
        new(Vertices.Select((v, i) => (i % 3) switch { 0 => v + dx, 1 => v + dy, _ => v }).ToArray(), Triangles);
}

public sealed record DimCalPieceObject(string Name, IReadOnlyList<(string Name, DimCalMesh Mesh)> Parts);

/// <summary>Calibration pieces: the meshes, their layout on the bed and the geometry-only 3MF the wizard imports into a new project tab.</summary>
public static class DimCalPiece
{
    /// <summary>Feature height: the smallest first layer + n × layer height that is at least 4 mm.</summary>
    public static double FeatureHeight(double firstLayer, double layer)
    {
        if (!(firstLayer > 0) || !(layer > 0)) return 4;
        var n = Math.Max(0, (int)Math.Ceiling((4 - firstLayer) / layer - 1e-9));
        return Math.Round(firstLayer + n * layer, 6);
    }

    /// <summary>A prism of height <paramref name="height"/> over the cells of a rectangular grid (<paramref name="xs"/> ×
    /// <paramref name="ys"/>, both ascending) that <paramref name="filled"/> keeps; shared corners are shared vertices, so the
    /// union of the kept cells is one closed mesh.</summary>
    public static DimCalMesh Grid(double[] xs, double[] ys, Func<int, int, bool> filled, double height)
    {
        var top = new List<(double X, double Y)[]>();
        for (var i = 0; i + 1 < xs.Length; i++)
            for (var j = 0; j + 1 < ys.Length; j++)
                if (filled(i, j))
                {
                    top.Add([(xs[i], ys[j]), (xs[i + 1], ys[j]), (xs[i + 1], ys[j + 1])]);
                    top.Add([(xs[i], ys[j]), (xs[i + 1], ys[j + 1]), (xs[i], ys[j + 1])]);
                }
        return Extrude(top, height);
    }

    public static DimCalMesh Box(double x0, double y0, double x1, double y1, double height) => Grid([x0, x1], [y0, y1], (_, _) => true, height);

    /// <summary>A row of square cells of side <paramref name="cell"/> starting at (<paramref name="x0"/>, <paramref name="y0"/>), each
    /// with a round through hole (polygon of <paramref name="segments"/> sides, a multiple of 8, vertices on the circle). The top is the
    /// band between each circle and its cell square, sampled at the same angles; neighbouring cells meet in the same points, so the
    /// plate is one closed mesh.</summary>
    public static DimCalMesh HolePlate(double x0, double y0, double cell, IReadOnlyList<double> diameters, double height, int segments = 64)
    {
        if (segments % 8 != 0) throw new ArgumentOutOfRangeException(nameof(segments));
        var top = new List<(double X, double Y)[]>();
        for (var k = 0; k < diameters.Count; k++)
        {
            double cx = x0 + cell * (k + 0.5), cy = y0 + cell / 2, r = diameters[k] / 2, half = cell / 2;
            (double, double) Circle(int n) { var a = 2 * Math.PI * n / segments; return (cx + r * Math.Cos(a), cy + r * Math.Sin(a)); }
            (double, double) Square(int n)
            {
                if (n % (segments / 8) == 0)   // exact corners and edge midpoints
                {
                    var step = n / (segments / 8) % 8;
                    double ux = step switch { 0 => 1, 1 => 1, 2 => 0, 3 => -1, 4 => -1, 5 => -1, 6 => 0, _ => 1 };
                    double uy = step switch { 0 => 0, 1 => 1, 2 => 1, 3 => 1, 4 => 0, 5 => -1, 6 => -1, _ => -1 };
                    return (cx + half * ux, cy + half * uy);
                }
                var a = 2 * Math.PI * n / segments;
                double c = Math.Cos(a), s = Math.Sin(a), m = Math.Max(Math.Abs(c), Math.Abs(s));
                return (cx + half * c / m, cy + half * s / m);
            }
            for (var n = 0; n < segments; n++)
            {
                var (a, b) = (Circle(n), Circle(n + 1));
                var (c, d) = (Square(n + 1), Square(n));
                top.Add([a, d, c]);
                top.Add([a, c, b]);
            }
        }
        return Extrude(top, height);
    }

    /// <summary>Extrudes counter-clockwise top triangles (points equal within 1e-6 mm are one vertex) between z = 0 and
    /// <paramref name="height"/>: top up, bottom reversed, a wall under every top edge used by one triangle only.</summary>
    internal static DimCalMesh Extrude(IReadOnlyList<(double X, double Y)[]> top, double height)
    {
        var index = new Dictionary<(long, long), int>();
        var points = new List<(double X, double Y)>();
        int Point((double X, double Y) p)
        {
            var key = ((long)Math.Round(p.X * 1e6), (long)Math.Round(p.Y * 1e6));
            if (!index.TryGetValue(key, out var i)) { i = points.Count; index[key] = i; points.Add(p); }
            return i;
        }
        var triangles = top.Select(t => (A: Point(t[0]), B: Point(t[1]), C: Point(t[2]))).Where(t => t.A != t.B && t.B != t.C && t.A != t.C).ToArray();
        var n = points.Count;
        var vertices = new double[n * 6];
        for (var i = 0; i < n; i++)
        {
            vertices[3 * i] = points[i].X; vertices[3 * i + 1] = points[i].Y; vertices[3 * i + 2] = 0;
            vertices[3 * (n + i)] = points[i].X; vertices[3 * (n + i) + 1] = points[i].Y; vertices[3 * (n + i) + 2] = height;
        }
        var edges = new Dictionary<(int, int), int>();
        foreach (var (a, b, c) in triangles)
            foreach (var (p, q) in new[] { (a, b), (b, c), (c, a) })
            {
                var key = p < q ? (p, q) : (q, p);
                edges[key] = edges.GetValueOrDefault(key) + 1;
            }
        var result = new List<int>();
        foreach (var (a, b, c) in triangles)
        {
            result.AddRange([n + a, n + b, n + c]);
            result.AddRange([a, c, b]);
            foreach (var (p, q) in new[] { (a, b), (b, c), (c, a) })
                if (edges[p < q ? (p, q) : (q, p)] == 1)
                    result.AddRange([p, q, n + q, p, n + q, n + p]);   // outward: to the right of p -> q
        }
        return new(vertices, result.ToArray());
    }

    /// <summary>The general piece of one head (80 × 50 mm): an L of arms 80 (X) and 50 (Y), 6 mm wide; squares of 10 and 20 mm (the 20 mm
    /// one also gives the bottom width); a plate with through holes of 10 and 6 mm.</summary>
    public static IReadOnlyList<(string Name, DimCalMesh Mesh)> GeneralParts(double height) =>
    [
        ("L 80 x 50", Grid([0, 6, 80], [0, 6, 50], (i, j) => i == 0 || j == 0, height)),
        ("square 20", Box(14, 14, 34, 34, height)),
        ("square 10", Box(42, 14, 52, 24, height)),
        ("holes 10, 6", HolePlate(42, 28, 18, [10, 6], height)),
    ];

    /// <summary>Where each piece goes: pieces in rows of two (one when two do not fit), at least <paramref name="gap"/> apart (the
    /// sequential printing clearance between their outlines; their boxes are used, which contain the outlines), centred on the bed.
    /// Null when they do not fit. Returns the offset of each piece's box minimum corner.</summary>
    public static IReadOnlyList<(double X, double Y)>? Layout(IReadOnlyList<(double Width, double Depth)> pieces, (double MinX, double MinY, double MaxX, double MaxY) bed,
        double gap, double margin = 2)
    {
        if (pieces.Count == 0) return [];
        for (var columns = Math.Min(2, pieces.Count); columns >= 1; columns--)
        {
            var rows = (pieces.Count + columns - 1) / columns;
            var widths = Enumerable.Range(0, columns).Select(c => Enumerable.Range(0, rows).Select(r => r * columns + c).Where(k => k < pieces.Count).Max(k => pieces[k].Width)).ToArray();
            var depths = Enumerable.Range(0, rows).Select(r => Enumerable.Range(0, columns).Select(c => r * columns + c).Where(k => k < pieces.Count).Max(k => pieces[k].Depth)).ToArray();
            double totalW = widths.Sum() + gap * (columns - 1), totalD = depths.Sum() + gap * (rows - 1);
            if (totalW > bed.MaxX - bed.MinX - 2 * margin || totalD > bed.MaxY - bed.MinY - 2 * margin) continue;
            double startX = (bed.MinX + bed.MaxX - totalW) / 2, startY = (bed.MinY + bed.MaxY - totalD) / 2;
            var result = new (double, double)[pieces.Count];
            for (var k = 0; k < pieces.Count; k++)
            {
                int r = k / columns, c = k % columns;
                result[k] = (startX + widths.Take(c).Sum() + gap * c, startY + depths.Take(r).Sum() + gap * r);
            }
            return result;
        }
        return null;
    }

    public static (double X, double Y)[]? BedOutline(IReadOnlyDictionary<string, string> config)
    {
        if (!config.TryGetValue("printable_area", out var text)) return null;
        var points = new List<(double, double)>();
        foreach (var point in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var xy = point.Split('x');
            if (xy.Length != 2 || !double.TryParse(xy[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                || !double.TryParse(xy[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)) return null;
            points.Add((x, y));
        }
        return points.Count >= 3 ? points.ToArray() : null;
    }

    public static bool Inside((double X, double Y)[] outline, double x, double y)
    {
        var inside = false;
        for (int i = 0, j = outline.Length - 1; i < outline.Length; j = i++)
        {
            var (xi, yi) = outline[i]; var (xj, yj) = outline[j];
            var cross = (xj - xi) * (y - yi) - (yj - yi) * (x - xi);
            if (Math.Abs(cross) <= 1e-6 * Math.Max(1, Math.Sqrt((xj - xi) * (xj - xi) + (yj - yi) * (yj - yi)))
                && x >= Math.Min(xi, xj) - 1e-6 && x <= Math.Max(xi, xj) + 1e-6 && y >= Math.Min(yi, yj) - 1e-6 && y <= Math.Max(yi, yj) + 1e-6) return true;
            if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
        }
        return inside;
    }

    public static bool BoxInside((double X, double Y)[] outline, double x0, double y0, double x1, double y1)
    {
        if (!Inside(outline, x0, y0) || !Inside(outline, x1, y0) || !Inside(outline, x0, y1) || !Inside(outline, x1, y1)) return false;
        const double e = 1e-6;
        if (outline.Any(p => p.X > x0 + e && p.X < x1 - e && p.Y > y0 + e && p.Y < y1 - e)) return false;
        (double, double)[] box = [(x0, y0), (x1, y0), (x1, y1), (x0, y1)];
        for (int i = 0, j = outline.Length - 1; i < outline.Length; j = i++)
            for (var k = 0; k < 4; k++)
                if (Cross(outline[j], outline[i], box[k], box[(k + 1) % 4])) return false;
        return true;

        // Proper crossing: each segment's ends strictly on both sides of the other's line.
        static bool Cross((double X, double Y) a, (double X, double Y) b, (double X, double Y) c, (double X, double Y) d)
        {
            static double Side((double X, double Y) p, (double X, double Y) q, (double X, double Y) r) => (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);
            double d1 = Side(a, b, c), d2 = Side(a, b, d), d3 = Side(c, d, a), d4 = Side(c, d, b);
            return (d1 > e && d2 < -e || d1 < -e && d2 > e) && (d3 > e && d4 < -e || d3 < -e && d4 > e);
        }
    }

    public static (double MinX, double MinY, double MaxX, double MaxY)? Bed(IReadOnlyDictionary<string, string> config)
    {
        if (!config.TryGetValue("printable_area", out var text)) return null;
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var point in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var xy = point.Split('x');
            if (xy.Length != 2 || !double.TryParse(xy[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                || !double.TryParse(xy[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)) return null;
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
        }
        return maxX > minX && maxY > minY ? (minX, minY, maxX, maxY) : null;
    }

    public static double Number(IReadOnlyDictionary<string, string> config, string key, double fallback) =>
        config.TryGetValue(key, out var text) && double.TryParse(PresetEdits.Items(text, false)[0].Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            && double.IsFinite(v) ? v : fallback;

    /// <summary>Writes the pieces as a plain 3MF: one object per piece, its parts joined into one mesh, named, placed with its box
    /// centre at the given position. The file is geometry only, imported into the new tab like any model.</summary>
    public static void Write3mf(Stream stream, IReadOnlyList<DimCalPieceObject> objects, IReadOnlyList<(double X, double Y)> positions, CancellationToken ct)
    {
        var c = CultureInfo.InvariantCulture;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        void Entry(string name, string text) { using var w = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false)); w.Write(text); }
        Entry("[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">\n"
            + " <Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>\n"
            + " <Default Extension=\"model\" ContentType=\"application/vnd.ms-package.3dmanufacturing-3dmodel+xml\"/>\n</Types>");
        Entry("_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">\n"
            + " <Relationship Target=\"/3D/3dmodel.model\" Id=\"rel-1\" Type=\"http://schemas.microsoft.com/3dmanufacturing/2013/01/3dmodel\"/>\n</Relationships>");
        var model = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<model unit=\"millimeter\" xml:lang=\"en-US\" xmlns=\"http://schemas.microsoft.com/3dmanufacturing/core/2015/02\">\n <resources>\n");
        var build = new StringBuilder(" <build>\n");
        for (var k = 0; k < objects.Count; k++)
        {
            ct.ThrowIfCancellationRequested();
            var obj = objects[k];
            // The object's mesh around its box centre; the build item places the centre.
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            foreach (var (_, mesh) in obj.Parts) { var b = mesh.Bounds(); minX = Math.Min(minX, b.MinX); minY = Math.Min(minY, b.MinY); maxX = Math.Max(maxX, b.MaxX); maxY = Math.Max(maxY, b.MaxY); }
            double cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;
            var id = (k + 1).ToString(c);
            model.Append("  <object id=\"").Append(id).Append("\" name=\"").Append(SecurityElement.Escape(obj.Name)).Append("\" type=\"model\">\n   <mesh>\n    <vertices>\n");
            foreach (var (_, mesh) in obj.Parts)
                for (var i = 0; i + 2 < mesh.Vertices.Length; i += 3)
                    model.Append("     <vertex x=\"").Append(N(mesh.Vertices[i] - cx)).Append("\" y=\"").Append(N(mesh.Vertices[i + 1] - cy)).Append("\" z=\"").Append(N(mesh.Vertices[i + 2])).Append("\"/>\n");
            model.Append("    </vertices>\n    <triangles>\n");
            var offset = 0;
            foreach (var (_, mesh) in obj.Parts)
            {
                for (var i = 0; i + 2 < mesh.Triangles.Length; i += 3)
                    model.Append("     <triangle v1=\"").Append((offset + mesh.Triangles[i]).ToString(c)).Append("\" v2=\"").Append((offset + mesh.Triangles[i + 1]).ToString(c))
                        .Append("\" v3=\"").Append((offset + mesh.Triangles[i + 2]).ToString(c)).Append("\"/>\n");
                offset += mesh.Vertices.Length / 3;
            }
            model.Append("    </triangles>\n   </mesh>\n  </object>\n");
            var (px, py) = positions[k];
            build.Append("  <item objectid=\"").Append(id).Append("\" transform=\"1 0 0 0 1 0 0 0 1 ").Append(N(px)).Append(' ')
                .Append(N(py)).Append(" 0\"/>\n");
        }
        model.Append(" </resources>\n").Append(build).Append(" </build>\n</model>\n");
        Entry("3D/3dmodel.model", model.ToString());
        static string N(double v) => Math.Round(v, 6).ToString("0.######", CultureInfo.InvariantCulture);
    }
}
