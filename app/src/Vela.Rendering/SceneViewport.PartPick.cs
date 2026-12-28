using System.Numerics;
using Avalonia;
using Vela.Contracts;
namespace Vela.Rendering;

// Where a tool puts something on a part nobody pointed at (Bambu find_closest / on_shortcut_key): on the surface under the centroid of the
// part's outline on the screen; of several parts the one whose centroid is nearest the view's centre.
public sealed partial class SceneViewport
{
    private const int PartPickGrid = 32;

    /// <summary>The surface of the accepted model parts under the centroid of a part's screen outline, the part nearest the view's centre first.
    /// Where the outline's centroid falls beside the material (a ring, a bent figure), the hit nearest to it on a grid over the outline's
    /// box (known difference: Bambu gives up there). Null: nothing accepted is in front of the camera.</summary>
    public PaintHit? PickPart(Func<int, int, int, bool> accept)
    {
        var centre = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var parts = new List<(Point Centroid, Rect Box)>();
        foreach (var mesh in scene)
            if (mesh.IsModelPart && accept(mesh.ObjectIndex, mesh.InstanceIndex, mesh.VolumeIndex) && ScreenOutline(mesh) is { } outline) parts.Add(outline);
        parts.Sort((a, b) => SquaredDistance(a.Centroid, centre).CompareTo(SquaredDistance(b.Centroid, centre)));
        foreach (var (centroid, _) in parts)
            if (Pick(centroid, accept) is { } hit) return hit;
        foreach (var (centroid, box) in parts)
        {
            var points = from x in Enumerable.Range(0, PartPickGrid)
                         from y in Enumerable.Range(0, PartPickGrid)
                         let p = new Point(box.X + (x + .5) * box.Width / PartPickGrid, box.Y + (y + .5) * box.Height / PartPickGrid)
                         orderby SquaredDistance(p, centroid)
                         select p;
            foreach (var p in points)
                if (Pick(p, accept) is { } hit) return hit;
        }
        return null;
    }

    private static double SquaredDistance(Point a, Point b) => (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y);

    /// <summary>The centroid of the convex hull of <paramref name="mesh"/> on the screen, and its box. Of the vertices only the leftmost and
    /// rightmost of each pixel row can be on the hull, which keeps a mesh of millions of vertices cheap.</summary>
    private (Point Centroid, Rect Box)? ScreenOutline(RenderMesh mesh)
    {
        var rows = new Dictionary<int, (Point Left, Point Right)>();
        double left = double.MaxValue, top = double.MaxValue, right = double.MinValue, bottom = double.MinValue;
        var vertices = mesh.Mesh.Vertices.AsSpan();
        for (var i = 0; i + 2 < vertices.Length; i += 3)
        {
            if (ProjectToViewport(MeshPicker.Transform(vertices.Slice(i, 3), mesh.Transform)) is not { } p || Math.Abs(p.Y) > 1e6 || Math.Abs(p.X) > 1e6) continue;
            left = Math.Min(left, p.X); right = Math.Max(right, p.X); top = Math.Min(top, p.Y); bottom = Math.Max(bottom, p.Y);
            var row = (int)Math.Floor(p.Y);
            if (!rows.TryGetValue(row, out var ends)) rows[row] = (p, p);
            else if (p.X < ends.Left.X) rows[row] = (p, ends.Right);
            else if (p.X > ends.Right.X) rows[row] = (ends.Left, p);
        }
        if (rows.Count == 0) return null;
        var box = new Rect(left, top, right - left, bottom - top);
        var hull = ScreenHull(rows.Values.SelectMany(e => new[] { e.Left, e.Right }));
        double area = 0, x = 0, y = 0;
        for (var i = 0; i < hull.Count; i++)
        {
            var (a, b) = (hull[i] - box.Center, hull[(i + 1) % hull.Count] - box.Center);
            var cross = a.X * b.Y - b.X * a.Y;
            area += cross; x += (a.X + b.X) * cross; y += (a.Y + b.Y) * cross;
        }
        return (Math.Abs(area) < 1e-6 ? box.Center : new Point(box.Center.X + x / (3 * area), box.Center.Y + y / (3 * area)), box);
    }

    /// <summary>Andrew's monotone chain.</summary>
    private static List<Point> ScreenHull(IEnumerable<Point> points)
    {
        var sorted = points.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToArray();
        if (sorted.Length < 3) return [.. sorted];
        var hull = new List<Point>();
        void Chain(IEnumerable<Point> along)
        {
            var from = hull.Count;
            foreach (var p in along)
            {
                while (hull.Count - from >= 2 && Turn(hull[^2], hull[^1], p) <= 0) hull.RemoveAt(hull.Count - 1);
                hull.Add(p);
            }
            hull.RemoveAt(hull.Count - 1);   // the other chain starts with it
        }
        Chain(sorted);
        Chain(sorted.Reverse());
        return hull;
        static double Turn(Point a, Point b, Point c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
    }
}
