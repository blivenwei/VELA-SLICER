using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Simplification;

namespace SlicerNet.Core.Support;

/// <summary>
/// 普通支撑的 grid 图样〔Lix：SupportMaterial.cpp <c>SupportGridParams</c> / <c>SupportGridPattern</c> / <c>rasterize_polygons</c> /
/// <c>extract_support</c> 等〕：支撑岛按格距光栅化，在每个格内铺满到全格
/// ，
/// 描像素轮廓、移角点、减裁剪区，只保留含原支撑采样点的块。按原版行为自写，不翻译代码。取整：光栅化按像素覆盖率 ≥ 1/256 置位（原版 8 位抗锯齿扫描线，非零绕数），坐标按 1/256 像素量化后用 binary64 求覆盖；
/// 像素边界上可有个别像素与原版不同。
/// </summary>
internal sealed class SupportGrid
{
    /// <summary>切片用扩张的附加量 5 nm、传递扩张 −3 nm〔Lix：SupportMaterial.cpp〕。</summary>
    internal const long SliceExtraNm = 5;
    internal const long PropagateNm = -3;

    private const int Sub = 256;

    internal const long SnugClosingNm = 2_000_000;

    private readonly PolygonSet _support;
    private readonly PolygonSet _trimming;
    private readonly double _angleRad;
    private readonly Point2 _frame;
    private readonly double _pixel;
    private readonly Point2 _origin;
    private readonly int _w;
    private readonly int _h;
    private readonly byte[] _grid;
    private readonly bool _snug;
    private readonly long _flowSpacingNm;

    /// <summary>
    /// <paramref name="support"/>：支撑岛（已按裁剪区裁过）；<paramref name="trimming"/>：裁剪区；<paramref name="gridSpacingNm"/>：格距
    /// g（<c>support_base_pattern_spacing</c> + 流线距）；<paramref name="angleDeg"/>：<c>support_angle</c>；
    /// <paramref name="flowSpacingNm"/>：支撑流线距（原版 grid 参数的 extrusion_width 取的是线距）；<paramref name="frameOrigin"/>：物体坐标原点在任务坐标中的位置（实例锚点
    /// P_I）。
    /// 原版在物体坐标（原点为物体中心）里旋转并对齐格距，本引擎先减 P_I，提取后加回，格位因此与实例位置无关。<paramref name="snug"/>：<c>support_style</c> = snug：不光栅化，提取时只做闭运算与外平滑，见
    /// <see cref="Extract"/>。
    /// </summary>
    internal SupportGrid(PolygonSet support, PolygonSet trimming, long gridSpacingNm, double angleDeg, long flowSpacingNm, Point2 frameOrigin, bool snug = false)
    {
        _snug = snug;
        _flowSpacingNm = flowSpacingNm;
        if (snug)
        {
            // 原版 snug 不准备格子，也不旋转。
            _support = support;
            _trimming = trimming;
            _grid = [];
            return;
        }

        _angleRad = angleDeg * Math.PI / 180.0;
        _frame = frameOrigin;
        support = Shift(support, -frameOrigin.X, -frameOrigin.Y);
        trimming = Shift(trimming, -frameOrigin.X, -frameOrigin.Y);
        _support = _angleRad != 0 ? Rotate(support, -_angleRad) : support;
        _trimming = _angleRad != 0 ? Rotate(trimming, -_angleRad) : trimming;
        BoundingBox2 box = TreeGeometry.Box(_support);
        if (box.IsEmpty)
        {
            _grid = [];
            return;
        }

        // 包围盒外扩 20 nm、左下角对齐格距；过采样 m = clamp(g / (s + 100), 1, 8)，像素 = max(s + 21, g / m)，再外扩一个像素〔Lix：SupportMaterial.cpp〕。
        long minX = AlignDown(box.Min.X - 20, gridSpacingNm), minY = AlignDown(box.Min.Y - 20, gridSpacingNm);
        long maxX = box.Max.X + 20, maxY = box.Max.Y + 20;
        int over = (int)Math.Clamp(gridSpacingNm / (flowSpacingNm + 100), 1, 8);
        _pixel = Math.Max(flowSpacingNm + 21.0, (double)gridSpacingNm / over);
        long px = RoundNm(_pixel); // 原版包围盒按 Point(double) 外扩，四舍五入
        minX -= px;
        minY -= px;
        maxX += px;
        maxY += px;
        _origin = new Point2(minX, minY);
        int rawW = (int)Math.Ceiling((maxX - minX) / _pixel), rawH = (int)Math.Ceiling((maxY - minY) / _pixel);
        int blocksX = (rawW + over - 1 - 2) / over, blocksY = (rawH + over - 1 - 2) / over;
        _w = (blocksX * over) + 2;
        _h = (blocksY * over) + 2;
        _grid = Rasterize(_support);
        byte[] mask = Erode(Rasterize(_trimming));
        SeedFill(mask, blocksX, blocksY, over);
    }

    /// <summary>提取（原版 extract_support）：像素轮廓按 <paramref name="offsetNm"/> 移角点（<paramref name="fillHoles"/> 时先补左右或上下两邻都有的像素），减去裁剪区，
    /// 只保留含原支撑采样点的块，旋转回去。snug 时：支撑岛按 2 mm 方角闭运算，再以支撑流线距向外平滑（<see cref="OutwardSmoothing"/>），不减裁剪区、不按采样点筛块，
    /// <paramref name="offsetNm"/> 与 <paramref name="fillHoles"/> 不起作用〔Lix：SupportMaterial.cpp〕。</summary>
    internal PolygonSet Extract(SupportGeo g, long offsetNm, bool fillHoles)
    {
        if (_snug)
        {
            if (_support.Count == 0)
            {
                return PolygonSet.Empty;
            }

            // 方角偏置不用斜接限，这里给的 3 不起作用（原版参数 jtSquare, 0）。
            PolygonSet closed = g.Offset(g.Offset(_support, SnugClosingNm, JoinKind.Square, 3), -SnugClosingNm, JoinKind.Square, 3);
            var rings = new List<Point2[]>();
            for (int i = 0; i < closed.Count; i++)
            {
                rings.AddRange(closed[i].Rings());
            }

            return g.UnionRings(OutwardSmoothing.Smooth(rings, _flowSpacingNm));
        }

        if (_grid.Length == 0)
        {
            return PolygonSet.Empty;
        }

        PolygonSet contours = g.UnionRings(Contours(offsetNm, fillHoles));
        PolygonSet islands = g.Difference(contours, _trimming);
        if (islands.Count == 0)
        {
            return PolygonSet.Empty;
        }

        List<Point2> samples = Samples(g, offsetNm > 0 ? _support : g.Intersect(_support, islands));
        var kept = new List<Point2[]>();
        for (int i = 0; i < islands.Count; i++)
        {
            Polygon island = islands[i];
            BoundingBox2 bb = BoundingBox2.Of(island.Outer);
            int lo = LowerBound(samples, new Point2(bb.Min.X - 1, bb.Min.Y - 1));
            for (int s = lo; s < samples.Count && samples[s].CompareTo(new Point2(bb.Max.X + 1, bb.Max.Y + 1)) <= 0; s++)
            {
                Point2 p = samples[s];
                if (p.X >= bb.Min.X && p.X <= bb.Max.X && p.Y >= bb.Min.Y && p.Y <= bb.Max.Y && InsideEvenOdd(island, p))
                {
                    kept.AddRange(island.Rings());
                    break;
                }
            }
        }

        PolygonSet result = g.UnionRings(kept);
        return Shift(_angleRad != 0 ? Rotate(result, _angleRad) : result, _frame.X, _frame.Y);
    }

    // ------------------------------------------------------------ 光栅

    /// <summary>非零绕数扫描线光栅（原版 rasterize_polygons，AGG 2.4 的 rasterizer_scanline_aa）：顶点换到像素单位乘 256 后远离零取整；各边按整数格单元算法累积 cover 与 area；v =
    /// 累积 cover·512 − area，算术右移 9 位不为 0 即置位（负向覆盖右移向下取整，|v| &lt; 512 的负值也置位，正值要满 512）
    /// 〔Lix：SupportMaterial.cpp；agg_rasterizer_cells_aa.h、agg_rasterizer_scanline_aa.h〕。</summary>
    private byte[] Rasterize(PolygonSet set)
    {
        var cells = new CellAccumulator(_w, _h);
        for (int i = 0; i < set.Count; i++)
        {
            foreach (Point2[] ring in set[i].Rings())
            {
                for (int k = 0; k < ring.Length; k++)
                {
                    Point2 a = ring[k], b = ring[(k + 1) % ring.Length];
                    cells.Line(Q(a.X - _origin.X), Q(a.Y - _origin.Y), Q(b.X - _origin.X), Q(b.Y - _origin.Y));
                }
            }
        }

        var data = new byte[_w * _h];
        for (int r = 0; r < _h; r++)
        {
            long acc = 0;
            for (int c = 0; c < _w; c++)
            {
                int i = (r * _w) + c;
                acc += cells.Cover[i];
                long v = (acc << 9) - cells.Area[i];
                data[i] = (v >> 9) != 0 ? (byte)1 : (byte)0;
            }
        }

        return data;
    }

    // 像素单位 × 256，远离零取整（原版 iround）。
    private long Q(long nm)
    {
        double v = nm / _pixel * Sub;
        return (long)(v < 0 ? v - 0.5 : v + 0.5);
    }

    /// <summary>
    /// 格单元累积：当前格 (x, y) 收 cover 与 area 增量。行外的丢弃；左侧越界的只把 cover 记到本行第 0 格（横扫时照样向右累积），右侧越界的丢弃。
    /// </summary>
    private sealed class CellAccumulator(int w, int h)
    {
        internal readonly long[] Cover = new long[w * h];
        internal readonly long[] Area = new long[w * h];
        private const long DxLimit = 16384L << 8;
        private long _x;
        private long _y;

        private void Set(long x, long y)
        {
            _x = x;
            _y = y;
        }

        private void Add(long cover, long area)
        {
            if (_y < 0 || _y >= h || _x >= w)
            {
                return;
            }

            if (_x < 0)
            {
                Cover[_y * w] += cover;
                return;
            }

            long i = (_y * w) + _x;
            Cover[i] += cover;
            Area[i] += area;
        }

        /// <summary>一条边（亚像素整数坐标）。</summary>
        internal void Line(long x1, long y1, long x2, long y2)
        {
            long dx = x2 - x1, dy = y2 - y1;
            if (dx >= DxLimit || dx <= -DxLimit)
            {
                // 原版超长边先按中点分两半各画一遍，之后不返回、整条边照样再画（盘面尺寸下走不到）。
                long cx = (x1 + x2) >> 1, cy = (y1 + y2) >> 1;
                Line(x1, y1, cx, cy);
                Line(cx, cy, x2, y2);
            }

            long ey1 = y1 >> 8, ey2 = y2 >> 8;
            long fy1 = y1 & 255, fy2 = y2 & 255;
            Set(x1 >> 8, ey1);
            if (ey1 == ey2)
            {
                Hline(ey1, x1, fy1, x2, fy2);
                return;
            }

            long incr = 1, first = Sub, delta;
            if (dx == 0)
            {
                // 竖边：只落在一列，各行 area 相同。
                long ex = x1 >> 8, twoFx = (x1 - (ex << 8)) << 1;
                if (dy < 0)
                {
                    first = 0;
                    incr = -1;
                }

                delta = first - fy1;
                Add(delta, twoFx * delta);
                ey1 += incr;
                Set(ex, ey1);
                delta = first + first - Sub;
                while (ey1 != ey2)
                {
                    Add(delta, twoFx * delta);
                    ey1 += incr;
                    Set(ex, ey1);
                }

                delta = fy2 - Sub + first;
                Add(delta, twoFx * delta);
                return;
            }

            long p = (Sub - fy1) * dx;
            if (dy < 0)
            {
                p = fy1 * dx;
                first = 0;
                incr = -1;
                dy = -dy;
            }

            delta = p / dy;
            long mod = p % dy;
            if (mod < 0)
            {
                delta--;
                mod += dy;
            }

            long xFrom = x1 + delta;
            Hline(ey1, x1, fy1, xFrom, first);
            ey1 += incr;
            Set(xFrom >> 8, ey1);
            if (ey1 != ey2)
            {
                p = Sub * dx;
                long lift = p / dy, rem = p % dy;
                if (rem < 0)
                {
                    lift--;
                    rem += dy;
                }

                mod -= dy;
                while (ey1 != ey2)
                {
                    delta = lift;
                    mod += rem;
                    if (mod >= 0)
                    {
                        mod -= dy;
                        delta++;
                    }

                    long xTo = xFrom + delta;
                    Hline(ey1, xFrom, Sub - first, xTo, first);
                    xFrom = xTo;
                    ey1 += incr;
                    Set(xFrom >> 8, ey1);
                }
            }

            Hline(ey1, xFrom, Sub - first, x2, fy2);
        }

        /// <summary>一行内的子段：x 为亚像素整数，y1、y2 为行内亚像素高度。</summary>
        private void Hline(long ey, long x1, long y1, long x2, long y2)
        {
            long ex1 = x1 >> 8, ex2 = x2 >> 8;
            long fx1 = x1 & 255, fx2 = x2 & 255;
            if (y1 == y2)
            {
                Set(ex2, ey);
                return;
            }

            long delta;
            if (ex1 == ex2)
            {
                delta = y2 - y1;
                Add(delta, (fx1 + fx2) * delta);
                return;
            }

            long p = (Sub - fx1) * (y2 - y1), first = Sub, incr = 1, dx = x2 - x1;
            if (dx < 0)
            {
                p = fx1 * (y2 - y1);
                first = 0;
                incr = -1;
                dx = -dx;
            }

            delta = p / dx;
            long mod = p % dx;
            if (mod < 0)
            {
                delta--;
                mod += dx;
            }

            Add(delta, (fx1 + first) * delta);
            ex1 += incr;
            Set(ex1, ey);
            y1 += delta;
            if (ex1 != ex2)
            {
                p = Sub * (y2 - y1 + delta);
                long lift = p / dx, rem = p % dx;
                if (rem < 0)
                {
                    lift--;
                    rem += dx;
                }

                mod -= dx;
                while (ex1 != ex2)
                {
                    delta = lift;
                    mod += rem;
                    if (mod >= 0)
                    {
                        mod -= dx;
                        delta++;
                    }

                    Add(delta, Sub * delta);
                    y1 += delta;
                    ex1 += incr;
                    Set(ex1, ey);
                }
            }

            delta = y2 - y1;
            Add(delta, (fx2 + Sub - first) * delta);
        }
    }

    /// <summary>裁剪区像素腐蚀一圈（原版 dilate_trimming_region：本像素与 8 邻都置位时才保留）。</summary>
    private byte[] Erode(byte[] t)
    {
        var d = new byte[t.Length];
        for (int r = 1; r + 1 < _h; r++)
        {
            for (int c = 1; c + 1 < _w; c++)
            {
                bool b = true;
                for (int dr = -1; dr <= 1 && b; dr++)
                {
                    for (int dc = -1; dc <= 1 && b; dc++)
                    {
                        b = t[((r + dr) * _w) + c + dc] != 0;
                    }
                }

                d[(r * _w) + c] = b ? (byte)1 : (byte)0;
            }
        }

        return d;
    }

    /// <summary>
    /// 格内铺满（原版 seed_fill_block）：每个 m × m 格内，自上而下、再自下而上各扫一遍，每行先纵向传、再横向左右传；
    /// 邻像素有支撑、且本像素与邻像素都不在腐蚀后的裁剪区内时置位。
    /// </summary>
    private void SeedFill(byte[] mask, int blocksX, int blocksY, int m)
    {
        for (int br = 0; br < blocksY; br++)
        {
            for (int bc = 0; bc < blocksX; bc++)
            {
                int baseAddr = (bc * m) + 1 + (((br * m) + 1) * _w);
                void Step(int r, int c, int offset)
                {
                    int addr = baseAddr + (r * _w) + c;
                    int addr2 = addr + offset;
                    if (_grid[addr2] != 0 && mask[addr] == 0 && mask[addr2] == 0)
                    {
                        _grid[addr] = 1;
                    }
                }

                void Row(int r)
                {
                    for (int c = 1; c < m; c++)
                    {
                        Step(r, c, -1);
                    }

                    for (int c = m - 2; c >= 0; c--)
                    {
                        Step(r, c, +1);
                    }
                }

                for (int r = 0; r < m; r++)
                {
                    if (r > 0)
                    {
                        for (int c = 0; c < m; c++)
                        {
                            Step(r, c, -_w);
                        }
                    }

                    Row(r);
                }

                for (int r = m - 2; r >= 0; r--)
                {
                    for (int c = 0; c < m; c++)
                    {
                        Step(r, c, +_w);
                    }

                    Row(r);
                }
            }
        }
    }

    // ------------------------------------------------------------ 轮廓

    /// <summary>
    /// 像素边界的轮廓（原版 contours_simplified）：相邻像素状态不同处出一条单位边（外轮廓顺时针），首尾相接成环；一个端点有多条可接的边时，
    /// 优先取左转（叉积 &gt; 0）的那条。只保留拐角点并按偏移量沿两向移动（正偏移向外），换回 nm；返回的环已反向为外轮廓逆时针。
    /// </summary>
    private List<Point2[]> Contours(long offset, bool fillHoles)
    {
        byte[] inside = _grid;
        if (fillHoles)
        {
            inside = (byte[])_grid.Clone();
            for (int r = 1; r + 1 < _h; r++)
            {
                for (int c = 1; c + 1 < _w; c++)
                {
                    int a = (r * _w) + c;
                    if ((_grid[a - 1] != 0 && _grid[a + 1] != 0) || (_grid[a - _w] != 0 && _grid[a + _w] != 0))
                    {
                        inside[a] = 1;
                    }
                }
            }
        }

        var lines = new List<(Point2 A, Point2 B)>();
        for (int r = 1; r < _h; r++)
        {
            for (int c = 1; c < _w; c++)
            {
                int a = (r * _w) + c;
                bool left = inside[a - 1] != 0, top = inside[a - _w] != 0, cur = inside[a] != 0;
                if (left != cur)
                {
                    lines.Add(left ? (new Point2(c, r + 1), new Point2(c, r)) : (new Point2(c, r), new Point2(c, r + 1)));
                }

                if (top != cur)
                {
                    lines.Add(top ? (new Point2(c, r), new Point2(c + 1, r)) : (new Point2(c + 1, r), new Point2(c, r)));
                }
            }
        }

        var starts = new List<(Point2 P, int Line)>(lines.Count);
        for (int i = 0; i < lines.Count; i++)
        {
            starts.Add((lines[i].A, i));
        }

        Collections.StableSort.Sort(starts, Comparer<(Point2 P, int Line)>.Create(static (x, y) => x.P.CompareTo(y.P)));
        var done = new bool[lines.Count];
        var rings = new List<Point2[]>();
        for (int cand = 0; cand < lines.Count; cand++)
        {
            if (done[cand])
            {
                continue;
            }

            var poly = new List<Point2>();
            done[cand] = true;
            poly.Add(lines[cand].B);
            int cur = cand;
            while (true)
            {
                int lo = LowerBound(starts, lines[cur].B);
                int next = -1;
                bool closed = false;
                for (int s = lo; s < starts.Count && starts[s].P == lines[cur].B; s++)
                {
                    int li = starts[s].Line;
                    if (li == cand)
                    {
                        closed = true;
                        break;
                    }

                    if (done[li])
                    {
                        continue;
                    }

                    if (next == -1)
                    {
                        next = li;
                    }
                    else
                    {
                        Point2 v1 = Sub2(lines[cur].B, lines[cur].A), v2 = Sub2(lines[li].B, lines[li].A);
                        if ((v1.X * v2.Y) - (v2.X * v1.Y) > 0)
                        {
                            next = li;
                            break;
                        }
                    }
                }

                if (closed || next < 0)
                {
                    break;
                }

                done[next] = true;
                cur = next;
                poly.Add(lines[cur].B);
            }

            // 换回 nm，只留拐角并移角点。
            var pts = new List<Point2>(poly.Count);
            var nm = new Point2[poly.Count];
            for (int j = 0; j < poly.Count; j++)
            {
                nm[j] = new Point2((long)(poly[j].X * _pixel) + _origin.X, (long)(poly[j].Y * _pixel) + _origin.Y);
            }

            for (int j = 0; j < nm.Length; j++)
            {
                Point2 prev = nm[j == 0 ? nm.Length - 1 : j - 1], next2 = nm[j + 1 == nm.Length ? 0 : j + 1];
                Point2 v = Sub2(next2, prev);
                if (v.X != 0 && v.Y != 0)
                {
                    long y = nm[j].Y + (v.X < 0 ? -offset : offset);
                    long x = nm[j].X + (v.Y > 0 ? -offset : offset);
                    pts.Add(new Point2(x, y));
                }
            }

            if (pts.Count >= 3)
            {
                pts.Reverse();
                rings.Add(pts.ToArray());
            }
        }

        return rings;
    }

    // ------------------------------------------------------------ 采样点

    /// <summary>每个岛 ⊖ 20 nm 后第一条环上至多 4 个等步长的点（原版 island_samples），排序。</summary>
    private static List<Point2> Samples(SupportGeo g, PolygonSet islands)
    {
        var pts = new List<Point2>();
        for (int i = 0; i < islands.Count; i++)
        {
            if (islands[i].Outer.Length <= 2)
            {
                continue;
            }

            PolygonSet shrunk = g.Offset(PolygonSet.Create([islands[i]]), -20, JoinKind.Miter, 3.0);
            if (shrunk.Count == 0)
            {
                continue;
            }

            ReadOnlySpan<Point2> ring = shrunk[0].Outer;
            int n = ring.Length, k = Math.Min(n, 4), stride = n / k;
            for (int j = 0; j < n; j += stride)
            {
                pts.Add(ring[j]);
            }
        }

        Collections.StableSort.Sort(pts);
        return pts;
    }

    /// <summary>奇偶射线判定（外轮廓与孔一起，原版 extract_support 的点在岛内判定）。</summary>
    private static bool InsideEvenOdd(Polygon island, Point2 p)
    {
        bool inside = false;
        foreach (Point2[] ring in island.Rings())
        {
            for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
            {
                if ((ring[i].Y > p.Y) != (ring[j].Y > p.Y))
                {
                    double x2 = ring[i].X + ((double)(ring[j].X - ring[i].X) * (p.Y - ring[i].Y) / (ring[j].Y - ring[i].Y));
                    if (p.X < x2)
                    {
                        inside = !inside;
                    }
                }
            }
        }

        return inside;
    }

    // ------------------------------------------------------------ 工具

    /// <summary>绕原点旋转，坐标四舍五入（原版 Point::rotate）。</summary>
    internal static PolygonSet Rotate(PolygonSet s, double rad)
    {
        if (s.Count == 0)
        {
            return s;
        }

        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        var polys = new List<(Point2[] Outer, Point2[][] Holes)>(s.Count);
        for (int i = 0; i < s.Count; i++)
        {
            Point2[] R(ReadOnlySpan<Point2> ring)
            {
                var o = new Point2[ring.Length];
                for (int k = 0; k < ring.Length; k++)
                {
                    double x = ring[k].X, y = ring[k].Y;
                    o[k] = new Point2(RoundNm((cos * x) - (sin * y)), RoundNm((cos * y) + (sin * x)));
                }

                return o;
            }

            var holes = new Point2[s[i].HoleCount][];
            for (int h = 0; h < holes.Length; h++)
            {
                holes[h] = R(s[i].Hole(h));
            }

            polys.Add((R(s[i].Outer), holes));
        }

        return PolygonSet.Create(polys);
    }

    /// <summary>整体平移。</summary>
    private static PolygonSet Shift(PolygonSet s, long dx, long dy)
    {
        if (s.Count == 0 || (dx == 0 && dy == 0))
        {
            return s;
        }

        var polys = new List<(Point2[] Outer, Point2[][] Holes)>(s.Count);
        for (int i = 0; i < s.Count; i++)
        {
            Point2[] T(ReadOnlySpan<Point2> ring)
            {
                var o = new Point2[ring.Length];
                for (int k = 0; k < ring.Length; k++)
                {
                    o[k] = new Point2(ring[k].X + dx, ring[k].Y + dy);
                }

                return o;
            }

            var holes = new Point2[s[i].HoleCount][];
            for (int h = 0; h < holes.Length; h++)
            {
                holes[h] = T(s[i].Hole(h));
            }

            polys.Add((T(s[i].Outer), holes));
        }

        return PolygonSet.Create(polys);
    }

    private static long RoundNm(double v) => (long)Math.Floor(v + 0.5);

    private static long AlignDown(long v, long cell) => v < 0 ? ((v - cell + 1) / cell) * cell : (v / cell) * cell;

    private static Point2 Sub2(Point2 a, Point2 b) => new(a.X - b.X, a.Y - b.Y);

    private static int LowerBound(List<Point2> list, Point2 key)
    {
        int lo = 0, hi = list.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (list[mid].CompareTo(key) < 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    private static int LowerBound(List<(Point2 P, int Line)> list, Point2 key)
    {
        int lo = 0, hi = list.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (list[mid].P.CompareTo(key) < 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }
}
