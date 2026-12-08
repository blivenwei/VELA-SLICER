using Vela.Contracts;

namespace Vela.Application.Measure;

/// <summary>Plane grouping, plane borders and border features of one mesh, and the hover rule that picks a feature for a face and
/// a point. Line-by-line translation of Bambu Studio Measure.cpp. Differences: features are extracted from world-space vertices
/// (thresholds are world millimetres, a nonuniformly scaled hole is an ellipse; a mirroring transform flips the winding; vertices
/// are welded on a 1e-5 mm grid because the render mesh is a triangle soup); circle_ransac samples the evenly spread triples
/// (k, k+n/3, k+2n/3) instead of std::mt19937; a plane whose border walk failed uses the mean of its facet vertices as origin
/// (the original divides by zero).</summary>
public sealed class MeasureFeatures
{
    public const double FeatureHoverLimit = 0.5;

    private sealed class PlaneData
    {
        public readonly List<int> Facets = [];
        public List<List<Vec3d>> Borders = [];
        public List<MeasureFeature> SurfaceFeatures = [];
        public Vec3d Normal;
        public bool FeaturesExtracted;
    }

    private readonly Vec3d[] vertices;
    private readonly int[] indices;
    private readonly Vec3d[] faceNormals;
    private readonly int[] neighbors;
    private readonly List<PlaneData> planes = [];
    private readonly int[] faceToPlane;
    private readonly object gate = new();

    public int FaceCount => faceToPlane.Length;
    public int PlaneCount => planes.Count;
    public int PlaneOf(int face) => faceToPlane[face];
    public IReadOnlyList<int> PlaneFacets(int plane) => planes[plane].Facets;
    public Vec3d PlaneNormal(int plane) => planes[plane].Normal;

    /// <summary>Indexed triangle set (shared vertex indices). Facet order is kept: facet i is triangle i.</summary>
    public MeasureFeatures(IReadOnlyList<Vec3d> vertices, IReadOnlyList<int> indices)
    {
        if (indices.Count % 3 != 0) throw new ArgumentException("Triangle indices must come in threes.", nameof(indices));
        this.vertices = [.. vertices]; this.indices = [.. indices];
        foreach (var i in this.indices) if ((uint)i >= (uint)this.vertices.Length) throw new ArgumentException("Vertex index out of range.", nameof(indices));
        var n = this.indices.Length / 3;
        faceNormals = new Vec3d[n];
        for (var f = 0; f < n; f++)
        {
            var v0 = this.vertices[this.indices[f * 3]];
            faceNormals[f] = (this.vertices[this.indices[f * 3 + 1]] - v0).Cross(this.vertices[this.indices[f * 3 + 2]] - v0).Normalized();
        }
        neighbors = FaceNeighbors(this.vertices.Length, this.indices);
        faceToPlane = new int[n];
        UpdatePlanes();
    }

    /// <summary>World-space features of a render mesh.</summary>
    public static MeasureFeatures FromRenderMesh(RenderMesh mesh)
    {
        var t = mesh.Transform; var source = mesh.Mesh.Vertices;
        var welded = new Dictionary<(long, long, long), int>(); var points = new List<Vec3d>();
        var map = new int[source.Length / 3];
        for (var i = 0; i < map.Length; i++)
        {
            double x = source[i * 3], y = source[i * 3 + 1], z = source[i * 3 + 2];
            var p = new Vec3d(t[0] * x + t[1] * y + t[2] * z + t[3], t[4] * x + t[5] * y + t[6] * z + t[7], t[8] * x + t[9] * y + t[10] * z + t[11]);
            var key = ((long)Math.Round(p.X * 100000), (long)Math.Round(p.Y * 100000), (long)Math.Round(p.Z * 100000));
            if (!welded.TryGetValue(key, out var j)) { j = points.Count; welded.Add(key, j); points.Add(p); }
            map[i] = j;
        }
        double det = (double)t[0] * (t[5] * t[10] - t[6] * t[9]) - (double)t[1] * (t[4] * t[10] - t[6] * t[8]) + (double)t[2] * (t[4] * t[9] - t[5] * t[8]);
        var src = mesh.Mesh.Indices; var idx = new int[src.Length];
        for (var f = 0; f < src.Length / 3; f++)
        {
            idx[f * 3] = map[(int)src[f * 3]];
            idx[f * 3 + 1] = map[(int)src[f * 3 + (det < 0 ? 2 : 1)]];
            idx[f * 3 + 2] = map[(int)src[f * 3 + (det < 0 ? 1 : 2)]];
        }
        return new MeasureFeatures(points, idx);
    }

    /// <summary>create_face_neighbors_index (sequential): neighbour across edge j = (v_j, v_j+1) is the later facet holding the
    /// opposite edge (v_j+1, v_j) whose slot is still free.</summary>
    private static int[] FaceNeighbors(int vertexCount, int[] idx)
    {
        var n = idx.Length / 3; var result = new int[idx.Length]; Array.Fill(result, -1);
        var vertexFaces = new List<int>[vertexCount];
        for (var f = 0; f < n; f++) for (var k = 0; k < 3; k++) (vertexFaces[idx[f * 3 + k]] ??= []).Add(f);
        for (var face = 0; face < n; face++)
            for (var edge = 0; edge < 3; edge++)
            {
                if (result[face * 3 + edge] != -1) continue;
                var e0 = idx[face * 3 + edge]; var e1 = idx[face * 3 + (edge + 1) % 3];
                foreach (var other in vertexFaces[e0] ?? [])
                {
                    if (other <= face) continue;
                    var vi = idx[other * 3] == e1 ? 0 : idx[other * 3 + 1] == e1 ? 1 : idx[other * 3 + 2] == e1 ? 2 : -1;
                    if (vi < 0) continue;
                    if (e0 != idx[other * 3 + (vi + 1) % 3]) continue;
                    if (result[other * 3 + vi] != -1) continue;
                    result[face * 3 + edge] = other; result[other * 3 + vi] = face;
                    break;
                }
            }
        return result;
    }

    private readonly record struct Halfedge(int Face, int Side)
    {
        public bool IsInvalid => Face < 0;
        public static readonly Halfedge Invalid = new(-1, 0);
    }
    private int Source(Halfedge h) => indices[h.Face * 3 + h.Side];
    private int Target(Halfedge h) => indices[h.Face * 3 + (h.Side == 2 ? 0 : h.Side + 1)];
    private static Halfedge Next(Halfedge h) => h with { Side = (h.Side + 1) % 3 };
    private Halfedge Opposite(Halfedge h)
    {
        if (h.IsInvalid) return h;
        var faceIdx = neighbors[h.Face * 3 + h.Side];
        if (faceIdx < 0) return Halfedge.Invalid;
        var candidate = new Halfedge(faceIdx, 0);
        for (var i = 0; i < 3; i++) { if (Source(candidate) == Target(h)) return candidate; candidate = Next(candidate); }
        return Halfedge.Invalid;
    }
    private Halfedge NextAroundTarget(Halfedge h) => Opposite(Next(h));

    private void UpdatePlanes()
    {
        var numFacets = faceToPlane.Length;
        Array.Fill(faceToPlane, -1);
        static bool IsSameNormal(Vec3d a, Vec3d b) => Math.Abs(a.X - b.X) < 0.001 && Math.Abs(a.Y - b.Y) < 0.001 && Math.Abs(a.Z - b.Z) < 0.001;
        var facetQueue = new Stack<int>();
        var seed = 0; var normal = Vec3d.Zero;
        while (true)
        {
            for (; seed < numFacets; ++seed)
                if (faceToPlane[seed] == -1)
                {
                    facetQueue.Push(seed); normal = faceNormals[seed];
                    faceToPlane[seed] = planes.Count; planes.Add(new PlaneData());
                    break;
                }
            if (seed == numFacets) break;
            while (facetQueue.Count > 0)
            {
                var facet = facetQueue.Pop();
                if (!IsSameNormal(faceNormals[facet], normal)) continue;
                faceToPlane[facet] = planes.Count - 1;
                planes[^1].Facets.Add(facet);
                for (var j = 0; j < 3; j++)
                    if (neighbors[facet * 3 + j] is var nb and >= 0 && faceToPlane[nb] == -1) facetQueue.Push(nb);
            }
            planes[^1].Normal = normal;
            planes[^1].Facets.Sort();
        }

        for (var planeId = 0; planeId < planes.Count; planeId++)
            if (!WalkBorders(planeId)) planes[planeId].Borders.Clear();
    }

    /// <summary>Walks the border of one plane; false is the PLANE_FAILURE path.</summary>
    private bool WalkBorders(int planeId)
    {
        var facets = planes[planeId].Facets; var borders = planes[planeId].Borders;
        borders.Clear();
        var visited = new bool[facets.Count, 3];
        for (var faceId = 0; faceId < facets.Count; faceId++)
            for (var edgeId = 0; edgeId < 3; edgeId++)
            {
                var neighborIdx = neighbors[facets[faceId] * 3 + edgeId];
                if (neighborIdx == -1) return false;
                if (visited[faceId, edgeId] || faceToPlane[neighborIdx] == planeId) { visited[faceId, edgeId] = true; continue; }

                var he = new Halfedge(facets[faceId], edgeId);
                var lastBorder = new List<Vec3d>(4) { vertices[Source(he)] };
                borders.Add(lastBorder);
                var heStart = he;
                visited[facets.BinarySearch(he.Face), he.Side] = true;
                do
                {
                    var heOrig = he;
                    he = NextAroundTarget(he);
                    if (he.IsInvalid) return false;
                    var heSeen = new List<Halfedge>();
                    while (faceToPlane[he.Face] == planeId && he != heOrig)
                    {
                        heSeen.Add(he);
                        he = NextAroundTarget(he);
                        if (he.IsInvalid || heSeen.Contains(he)) return false;
                    }
                    he = Opposite(he);
                    if (he.IsInvalid) return false;
                    var pos = facets.BinarySearch(he.Face);
                    if (pos < 0) return false;
                    if (visited[pos, he.Side] && he != heStart) { lastBorder.RemoveRange(1, lastBorder.Count - 1); break; }
                    visited[pos, he.Side] = true;
                    lastBorder.Add(vertices[Source(he)]);
                    if (lastBorder.Count > 3 * facets.Count + 1) return false;
                } while (he != heStart);

                if (lastBorder.Count == 1) borders.RemoveAt(borders.Count - 1);
                else lastBorder.RemoveAt(lastBorder.Count - 1);
            }
        return true;
    }

    /// <summary>get_center_and_radius: fit in the plane frame, return (centre, radius, max radial error).</summary>
    private static (Vec3d Center, double Radius, double Error) GetCenterAndRadius(List<Vec3d> points, MeasureCompute.PlaneFrame frame)
    {
        var xs = new double[points.Count]; var ys = new double[points.Count]; double z = 0;
        for (var i = 0; i < points.Count; i++) { var p = frame.To(points[i]); xs[i] = p.X; ys[i] = p.Y; z = p.Z; }
        var iter = points.Count < 10 ? 2 : points.Count < 100 ? 4 : 6;
        var (cx, cy, radius, error) = CircleRansac(xs, ys, iter);
        return (frame.From(cx, cy, z), radius, error);
    }

    /// <summary>circle_ransac with deterministic samples (see the class remarks).</summary>
    private static (double X, double Y, double Radius, double Error) CircleRansac(double[] xs, double[] ys, int iterations)
    {
        var n = xs.Length;
        if (n < 3) return (0, 0, -1, double.MaxValue);
        double errMin = double.MaxValue, bx = 0, by = 0, br = -1;
        var step = n / 3;
        for (var k = 0; k < iterations; k++)
        {
            int i0 = k % n, i1 = (k + step) % n, i2 = (k + 2 * step) % n;
            var (cx, cy) = CircleCenter((xs[i0], ys[i0]), (xs[i1], ys[i1]), (xs[i2], ys[i2]), MeasureCompute.Epsilon);
            var r = 0.0; for (var i = 0; i < n; i++) r += Math.Sqrt((xs[i] - cx) * (xs[i] - cx) + (ys[i] - cy) * (ys[i] - cy));
            r /= n;
            var err = 0.0; for (var i = 0; i < n; i++) err = Math.Max(err, Math.Abs(Math.Sqrt((xs[i] - cx) * (xs[i] - cx) + (ys[i] - cy) * (ys[i] - cy)) - r));
            if (err < errMin) { errMin = err; bx = cx; by = cy; br = r; }
        }
        return (bx, by, br, errMin);
    }

    private static (double X, double Y) CircleCenter((double X, double Y) a, (double X, double Y) bsrc, (double X, double Y) csrc, double epsilon)
    {
        double bx = bsrc.X - a.X, by = bsrc.Y - a.Y, cx = csrc.X - a.X, cy = csrc.Y - a.Y;
        double lb = bx * bx + by * by, lc = cx * cx + cy * cy;
        var d = bx * cy - by * cx;
        if (Math.Abs(d) < epsilon)
        {
            var lbc = (csrc.X - bsrc.X) * (csrc.X - bsrc.X) + (csrc.Y - bsrc.Y) * (csrc.Y - bsrc.Y);
            return lb > lc && lb > lbc ? (0.5 * (a.X + bsrc.X), 0.5 * (a.Y + bsrc.Y))
                 : lc > lb && lc > lbc ? (0.5 * (a.X + csrc.X), 0.5 * (a.Y + csrc.Y))
                 : (0.5 * (bsrc.X + csrc.X), 0.5 * (bsrc.Y + csrc.Y));
        }
        double vx = lc * bx - lb * cx, vy = lc * by - lb * cy;
        return (a.X - vy / (2 * d), a.Y + vx / (2 * d));
    }

    private static bool IsApprox(double a, double b, double precision) => Math.Abs(a - b) < precision;

    private void ExtractFeatures(int planeIdx)
    {
        var plane = planes[planeIdx];
        var features = new List<MeasureFeature>();
        var normal = plane.Normal;
        var frame = new MeasureCompute.PlaneFrame(plane.Normal);
        var angles = new List<double>(); var lengths = new List<double>();

        foreach (var border in plane.Borders)
        {
            if (border.Count <= 1) continue;
            var done = false;
            if (border.Count > 4)
            {
                var (center, radius, err) = GetCenterAndRadius(border, frame);
                if (err < 0.05)
                {
                    // The whole border is one circle (or regular polygon): lengths of consecutive edges match (squared lengths within 0.01; the
                    // closing edge is not compared).
                    var isPolygon = border.Count > 4 && border.Count <= 8;
                    var lengthsMatch = true;
                    for (var k = 2; k < border.Count && lengthsMatch; k++)
                        lengthsMatch = IsApprox((border[k] - border[k - 1]).SquaredNorm(), (border[k - 1] - border[k - 2]).SquaredNorm(), 0.01);
                    if (lengthsMatch && (isPolygon || border.Count > 8))
                    {
                        if (isPolygon)
                            for (var j = 0; j < border.Count; j++)
                                features.Add(MeasureFeature.Edge(border[j == 0 ? border.Count - 1 : j - 1], border[j], center));
                        else features.Add(MeasureFeature.Circle(center, radius, plane.Normal));
                        done = true;
                    }
                }
            }
            if (!done) ExtractBorderSegments(border, normal, frame, plane.Normal, angles, lengths, features);
        }

        var cog = Vec3d.Zero; var counter = 0;
        foreach (var b in plane.Borders) foreach (var p in b) { cog += p; counter++; }
        if (counter > 0) cog /= counter;
        else
        {
            foreach (var f in plane.Facets) for (var k = 0; k < 3; k++) { cog += vertices[indices[f * 3 + k]]; counter++; }
            cog /= Math.Max(counter, 1);
        }
        var own = features.ToArray();
        features.Add(MeasureFeature.Plane(planeIdx, plane.Normal, cog) with { PlaneFeatures = own });
        plane.SurfaceFeatures = features;
        plane.Borders = [];
        plane.FeaturesExtracted = true;
    }

    /// <summary>Circular segments of a border that is not one circle, then the remaining edges.</summary>
    private static void ExtractBorderSegments(List<Vec3d> border, Vec3d normal, MeasureCompute.PlaneFrame frame, Vec3d planeNormal,
        List<double> angles, List<double> lengths, List<MeasureFeature> features)
    {
        static bool AreAnglesSame(double a, double b) => IsApprox(a, b, 0.01);
        static bool AreLengthsSame(double a, double b) => IsApprox(a, b, 0.01);
        var borderSize = border.Count;
        int OffsetToIndex(int idx, int offset) { var o = idx + offset; return o >= borderSize ? o - borderSize : o < 0 ? borderSize + o : o; }

        angles.Clear(); lengths.Clear();
        var firstDifferentAngleIdx = 0;
        for (var i = 0; i < borderSize; i++)
        {
            var v2 = border[i] - (i == 0 ? border[borderSize - 1] : border[i - 1]);
            var v1 = (i == borderSize - 1 ? border[0] : border[i + 1]) - border[i];
            var angle = Math.Atan2(-normal.Dot(v1.Cross(v2)), -v1.Dot(v2)) + Math.PI;
            if (angle > Math.PI) angle = 2 * Math.PI - angle;
            angles.Add(angle); lengths.Add(v2.Norm());
            if (firstDifferentAngleIdx == 0 && angles.Count > 1 && !AreAnglesSame(angles[^1], angles[^2])) firstDifferentAngleIdx = angles.Count - 1;
        }

        var startIdx = -1; var circle = false; var firstIter = true;
        var circles = new List<MeasureFeature>(); var edges = new List<MeasureFeature>();
        var circlesIdxs = new List<(int First, int Second)>();
        var singleCircle = new List<Vec3d>(); var singleCircleLength = 0.0;
        var firstPtIdx = OffsetToIndex(firstDifferentAngleIdx, 1);
        var idx = firstPtIdx;
        while (idx != firstPtIdx || firstIter)
        {
            if (AreAnglesSame(angles[idx], angles[OffsetToIndex(idx, -1)])
                && idx != OffsetToIndex(firstPtIdx, -1)
                && idx != startIdx)
            {
                if (!circle)
                {
                    circle = true;
                    singleCircle.Clear(); singleCircleLength = 0;
                    startIdx = OffsetToIndex(idx, -2);
                    singleCircle.Add(border[startIdx]); singleCircle.Add(border[OffsetToIndex(startIdx, 1)]);
                    singleCircleLength += lengths[OffsetToIndex(idx, -1)];
                }
                singleCircle.Add(border[idx]);
                singleCircleLength += lengths[idx];
            }
            else
            {
                if (circle && singleCircle.Count >= 5)
                {
                    singleCircle.Add(border[idx]);
                    singleCircleLength += lengths[idx];
                    var acceptCircle = true;
                    for (var j = OffsetToIndex(startIdx, 3); j != idx; j = OffsetToIndex(j, 1))
                        if (!AreLengthsSame(lengths[OffsetToIndex(j, -1)], lengths[j])) { acceptCircle = false; break; }
                    if (acceptCircle)
                    {
                        var (center, radius, err) = GetCenterAndRadius(singleCircle, frame);
                        acceptCircle &= err < 0.05;
                        acceptCircle &= singleCircleLength / radius > 0.9 * Math.PI / 2.0;
                        if (acceptCircle)
                        {
                            circlesIdxs.Add((startIdx, idx));
                            circles.Add(MeasureFeature.Circle(center, radius, planeNormal));
                        }
                    }
                }
                circle = false;
            }
            firstIter = false;
            idx = OffsetToIndex(idx, 1);
        }

        if (circlesIdxs.Count == 0)
        {
            for (var i = 1; i < borderSize; i++) edges.Add(MeasureFeature.Edge(border[i - 1], border[i]));
            // The original adds the closing edge reversed (border[0] -> border[n-1]), so the merge below cannot join it and the straight side
            // through the border start stays split in three. Added in walking order here.
            edges.Add(MeasureFeature.Edge(border[borderSize - 1], border[0]));
        }
        else if (circlesIdxs.Count > 1 || circlesIdxs[0].First != circlesIdxs[0].Second)
        {
            var i = circlesIdxs[0].Second; var circleIdx = 1;
            while (true)
            {
                i = OffsetToIndex(i, 1);
                edges.Add(MeasureFeature.Edge(border[OffsetToIndex(i, -1)], border[i]));
                if (circleIdx < circlesIdxs.Count && i == circlesIdxs[circleIdx].First) { i = circlesIdxs[circleIdx].Second; ++circleIdx; }
                if (i == circlesIdxs[0].First) break;
            }
        }

        for (var i = edges.Count - 1; i >= 0; --i)
        {
            var prev = i == 0 ? edges.Count - 1 : i - 1;
            var (firstStart, firstEnd) = edges[prev].GetEdge();
            var (secondStart, secondEnd) = edges[i].GetEdge();
            if (firstEnd.IsApproxAbs(secondStart)
                && IsApprox((firstEnd - firstStart).Normalized().Dot((secondEnd - secondStart).Normalized()), 1.0, MeasureCompute.Epsilon))
            {
                edges[prev] = MeasureFeature.Edge(firstStart, secondEnd);
                edges.RemoveAt(i);
            }
        }
        features.AddRange(circles);
        features.AddRange(edges);
    }

    /// <summary>Features of a plane; the last one is the plane itself.</summary>
    public IReadOnlyList<MeasureFeature> PlaneFeatures(int planeId)
    {
        lock (gate)
        {
            if (!planes[planeId].FeaturesExtracted) ExtractFeatures(planeId);
            return planes[planeId].SurfaceFeatures;
        }
    }

    /// <summary>The triangle edges of plane <paramref name="planeId"/> (world), each once: the measure view draws a plane as this
    /// wireframe.</summary>
    public IReadOnlyList<(Vec3d A, Vec3d B)> PlaneWireframe(int planeId)
    {
        var seen = new HashSet<(int, int)>(); var lines = new List<(Vec3d, Vec3d)>();
        foreach (var f in planes[planeId].Facets)
            for (var k = 0; k < 3; k++)
            {
                int a = indices[f * 3 + k], b = indices[f * 3 + (k + 1) % 3];
                if (seen.Add(a < b ? (a, b) : (b, a))) lines.Add((vertices[a], vertices[b]));
            }
        return lines;
    }

    /// <summary>The triangles of plane <paramref name="planeId"/> (world) with their face normals: the measure view fills a plane
    /// with them.</summary>
    public IReadOnlyList<(Vec3d A, Vec3d B, Vec3d C, Vec3d Normal)> PlaneTriangles(int planeId)
    {
        var result = new List<(Vec3d, Vec3d, Vec3d, Vec3d)>();
        foreach (var f in planes[planeId].Facets)
            result.Add((vertices[indices[f * 3]], vertices[indices[f * 3 + 1]], vertices[indices[f * 3 + 2]], faceNormals[f]));
        return result;
    }

    /// <summary>The feature to highlight for a hovered face and world point.</summary>
    public MeasureFeature? GetFeature(int faceIdx, Vec3d point, bool onlySelectPlane = false)
    {
        if ((uint)faceIdx >= (uint)faceToPlane.Length) return null;
        var features = PlaneFeatures(faceToPlane[faceIdx]);
        if (!onlySelectPlane)
        {
            var closest = -1; var minDist = double.MaxValue;
            var pointSf = MeasureFeature.Point(point);
            for (var i = 0; i < features.Count - 1; i++)
            {
                var res = MeasureCompute.GetMeasurement(features[i], pointSf);
                if (res.DistanceStrict is { } ds && ds.Dist < FeatureHoverLimit && ds.Dist < minDist) { minDist = ds.Dist; closest = i; }
            }
            if (closest != -1)
            {
                var f = features[closest];
                if (f.Type == MeasureFeatureType.Edge)
                {
                    var (sp, ep) = f.GetEdge();
                    var lenSq = (ep - sp).SquaredNorm();
                    var limitSq = Math.Max(0.025 * 0.025, Math.Min(0.5 * 0.5, 0.1 * 0.1 * lenSq));
                    if ((point - sp).SquaredNorm() < limitSq) return MeasureFeature.Point(sp);
                    if ((point - ep).SquaredNorm() < limitSq) return MeasureFeature.Point(ep);
                }
                return f;
            }
        }
        return features[^1];
    }
}
