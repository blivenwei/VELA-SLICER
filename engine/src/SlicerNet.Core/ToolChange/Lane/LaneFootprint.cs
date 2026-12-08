using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.ToolChange.Lane;

/// <summary>零件实际挤出的俯视占用：床坐标 1 mm 格，记除裙边、brim、塔以外的全部挤出（模型与支撑，各层），每条线按半线宽外扩、沿线每 0.25 mm 取点。分道塔近区 / 远区按它判（代替全部零件的合包围盒）。查询按整格算，偏严至多一格。</summary>
internal sealed class LaneFootprint
{
    internal const double CellMm = 1;
    private const double StepMm = 0.25;

    private readonly double x0, y0;
    private readonly int nx, ny;
    private readonly int[] sum; // 二维前缀和，(nx + 1) × (ny + 1)

    private LaneFootprint(double x0, double y0, int nx, int ny, bool[] cells)
    {
        this.x0 = x0;
        this.y0 = y0;
        this.nx = nx;
        this.ny = ny;
        sum = new int[(nx + 1) * (ny + 1)];
        for (int j = 0; j < ny; j++)
        {
            int row = 0;
            for (int i = 0; i < nx; i++)
            {
                row += cells[(j * nx) + i] ? 1 : 0;
                sum[((j + 1) * (nx + 1)) + i + 1] = sum[(j * (nx + 1)) + i + 1] + row;
            }
        }
    }

    /// <summary>不计入的挤出：裙边、物体 brim（只在首层，低于机身底面）、塔。</summary>
    private static bool Counted(ExtrusionRole role) => role is not (ExtrusionRole.Skirt or ExtrusionRole.Brim or ExtrusionRole.PrimeTower);

    /// <summary>由 P7 路径（任务坐标）求占用；没有计入的挤出时为 null。</summary>
    public static LaneFootprint? Of(IReadOnlyList<LayerToolpaths> layers, TaskTranslation translation)
    {
        ArgumentNullException.ThrowIfNull(layers);
        bool any = false;
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        ForEachLine(layers, translation, (ax, ay, bx, by, half) =>
        {
            any = true;
            minX = Math.Min(minX, Math.Min(ax, bx) - half - StepMm);
            minY = Math.Min(minY, Math.Min(ay, by) - half - StepMm);
            maxX = Math.Max(maxX, Math.Max(ax, bx) + half + StepMm);
            maxY = Math.Max(maxY, Math.Max(ay, by) + half + StepMm);
        });

        if (!any)
        {
            return null;
        }

        double gx = Math.Floor(minX / CellMm) * CellMm, gy = Math.Floor(minY / CellMm) * CellMm;
        int nx = Math.Max(1, (int)Math.Floor((maxX - gx) / CellMm) + 1), ny = Math.Max(1, (int)Math.Floor((maxY - gy) / CellMm) + 1);
        var cells = new bool[nx * ny];
        ForEachLine(layers, translation, (ax, ay, bx, by, half) =>
        {
            double len = Math.Sqrt(((bx - ax) * (bx - ax)) + ((by - ay) * (by - ay)));
            int steps = Math.Max(1, (int)Math.Ceiling(len / StepMm));
            for (int s = 0; s <= steps; s++)
            {
                double t = (double)s / steps, px = ax + ((bx - ax) * t), py = ay + ((by - ay) * t);
                int i0 = Index(px - half - StepMm, gx, nx), i1 = Index(px + half + StepMm, gx, nx);
                int j0 = Index(py - half - StepMm, gy, ny), j1 = Index(py + half + StepMm, gy, ny);
                for (int j = j0; j <= j1; j++)
                {
                    for (int i = i0; i <= i1; i++)
                    {
                        cells[(j * nx) + i] = true;
                    }
                }
            }
        });

        return new LaneFootprint(gx, gy, nx, ny, cells);
    }

    // 对每条计入的挤出线段（床坐标 mm）与半线宽调用 visit；闭合路径含回到首点的一段。
    private static void ForEachLine(IReadOnlyList<LayerToolpaths> layers, TaskTranslation translation, Action<double, double, double, double, double> visit)
    {
        foreach (LayerToolpaths layer in layers)
        {
            foreach (ToolBlock block in layer.Blocks)
            {
                foreach (PathSegment seg in block.Segments)
                {
                    foreach (ExtrusionPath path in seg.Paths)
                    {
                        if (!Counted(path.Role))
                        {
                            continue;
                        }

                        ReadOnlySpan<Point2> pts = path.Points;
                        double half = path.WidthNm / 2e6;
                        int n = path.Closed ? pts.Length : pts.Length - 1;
                        for (int k = 0; k < n; k++)
                        {
                            Point2 p = translation.ToBed(pts[k]), q = translation.ToBed(pts[(k + 1) % pts.Length]);
                            visit(p.X / 1e6, p.Y / 1e6, q.X / 1e6, q.Y / 1e6, half);
                        }

                        if (path.Arcs is { } arcs)
                        {
                            // 开圆弧拟合时写出的 G2 / G3 可偏离折线（拟合容差随 resolution）：登记的每段圆弧另按圆弧本身取点。
                            foreach (Geo.Arcs.ArcSegment arc in arcs.Ordered)
                            {
                                if (!arc.IsArc)
                                {
                                    continue;
                                }

                                int m = Math.Max(1, (int)Math.Ceiling(arc.Length / 1e6 / StepMm));
                                Point2 c = translation.ToBed(arc.Center), s0 = translation.ToBed(arc.StartPoint);
                                double cx = c.X / 1e6, cy = c.Y / 1e6, r = arc.Radius / 1e6, px = s0.X / 1e6, py = s0.Y / 1e6;
                                for (int k = 1; k <= m; k++)
                                {
                                    double a = arc.PolarStartTheta + (arc.AngleRadians * k / m);
                                    double qx = cx + (r * Math.Cos(a)), qy = cy + (r * Math.Sin(a));
                                    visit(px, py, qx, qy, half);
                                    (px, py) = (qx, qy);
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    private static int Index(double v, double origin, int n) => Math.Clamp((int)Math.Floor((v - origin) / CellMm), 0, n - 1);

    /// <summary>矩形（床坐标 mm，闭区间）与有挤出的格有无重叠。</summary>
    public bool Overlaps(Machine.PauseBox box)
    {
        if (box.X1 < x0 || box.Y1 < y0 || box.X0 > x0 + (nx * CellMm) || box.Y0 > y0 + (ny * CellMm))
        {
            return false;
        }

        int i0 = Index(box.X0, x0, nx), i1 = Index(box.X1, x0, nx), j0 = Index(box.Y0, y0, ny), j1 = Index(box.Y1, y0, ny);
        int w = nx + 1;
        int count = sum[((j1 + 1) * w) + i1 + 1] - sum[(j0 * w) + i1 + 1] - sum[((j1 + 1) * w) + i0] + sum[(j0 * w) + i0];
        return count > 0;
    }
}
