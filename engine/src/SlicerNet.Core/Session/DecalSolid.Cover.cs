using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Paint;

namespace SlicerNet.Core.Session;

/// <summary>覆盖网格：宿主入选面按轮廓与可见性细分、叶按全部分区边精确裁切、T 形接点修复，每个三角形打分区标签。</summary>
internal static partial class DecalSolid
{
    // ---- 点的来源 ----

    /// <summary>焊合点的来源：宿主顶点 A；宿主边 (A, B)，A &lt; B；宿主面 A 内部。</summary>
    internal readonly record struct Src(byte Kind, int A, int B)
    {
        public const byte Vertex = 0, Edge = 1, Face = 2;

        public static Src OfVertex(int v) => new(Vertex, v, -1);

        public static Src OfEdge(int a, int b) => new(Edge, Math.Min(a, b), Math.Max(a, b));

        public static Src OfFace(int f) => new(Face, f, -1);

        /// <summary>来源在宿主边 (a, b) 上（端点或边本身）。</summary>
        public bool OnEdge(int a, int b) => Kind == Vertex ? A == a || A == b : Kind == Edge && A == Math.Min(a, b) && B == Math.Max(a, b);
    }

    /// <summary>
    /// 按位置焊合（1e-7 mm，<c>Math.Round(x·1e7, AwayFromZero)</c> = <c>llround</c>，照 Clay <c>Weld</c>〔PaintClay.hpp〕），按插入次序编号。每个点记来源与卡片平面坐标（不可投影为 NaN）。
    /// 局部路径分两层：宿主记忆（只读，编号 0..n−1）+ 本贴花新增（编号从 n 接着排）。全扫描路径（<see cref="Seed"/>）下宿主层为空，与原来逐位相同。
    /// </summary>
    private sealed class Weld(Func<double, double, double, (double U, double V)> card)
    {
        private Dictionary<(long, long, long), int> _key = [];
        private readonly List<double> _xyz = [];
        private readonly List<double> _uv = [];
        private readonly List<Src> _source = [];

        // 宿主层（局部路径）：只读引用宿主记忆，卡片坐标按需算。
        private Dictionary<(long, long, long), int>? _baseKey;
        private double[] _baseXyz = [];
        private Src[] _baseSource = [];
        private double[] _baseUv = [];
        private bool[] _baseUvKnown = [];
        private int _base;

        public int Count => _base + _source.Count;

        /// <summary>键 → 编号（宿主记忆取走后这个焊合不再改动；只用于没有宿主层的焊合）。</summary>
        public Dictionary<(long, long, long), int> KeyMap => _key;

        /// <summary>空焊合换成宿主记忆里的焊合（键、坐标、来源原样复制），卡片坐标按编号次序逐点重算：与逐点 <see cref="Id"/> 插入宿主顶点的结果相同（全扫描路径）。</summary>
        public void Seed(HostMemo memo)
        {
            _key = new Dictionary<(long, long, long), int>(memo.Key);
            _xyz.AddRange(memo.Xyz);
            _source.AddRange(memo.Source);
            _uv.Capacity = memo.Source.Length * 2;
            for (int i = 0; i < memo.Source.Length; i++)
            {
                (double u, double v) = card(memo.Xyz[3 * i], memo.Xyz[(3 * i) + 1], memo.Xyz[(3 * i) + 2]);
                _uv.Add(u);
                _uv.Add(v);
            }
        }

        /// <summary>
        /// 空焊合以宿主记忆为只读的下层（局部路径）：不复制键表与坐标，编号、坐标、来源与 <see cref="Seed"/> 之后相同；
        /// 卡片坐标是顶点坐标的确定函数，按需算的值与逐点重算相同。
        /// </summary>
        public void Layer(HostMemo memo)
        {
            _baseKey = memo.Key;
            _baseXyz = memo.Xyz;
            _baseSource = memo.Source;
            _base = memo.Source.Length;
            _baseUv = new double[2 * _base];
            _baseUvKnown = new bool[_base];
        }

        public int Id(double x, double y, double z, Src src)
        {
            var k = (Q(x), Q(y), Q(z));
            if (_baseKey is not null && _baseKey.TryGetValue(k, out int id))
            {
                return id;
            }

            if (_key.TryGetValue(k, out id))
            {
                return id;
            }

            id = Count;
            _key.Add(k, id);
            _xyz.Add(x);
            _xyz.Add(y);
            _xyz.Add(z);
            (double u, double v) = card(x, y, z);
            _uv.Add(u);
            _uv.Add(v);
            _source.Add(src);
            return id;

            static long Q(double c) => Llround(c * 1e7);
        }

        public double X(int i) => i < _base ? _baseXyz[3 * i] : _xyz[3 * (i - _base)];

        public double Y(int i) => i < _base ? _baseXyz[(3 * i) + 1] : _xyz[(3 * (i - _base)) + 1];

        public double Z(int i) => i < _base ? _baseXyz[(3 * i) + 2] : _xyz[(3 * (i - _base)) + 2];

        public double U(int i) => i < _base ? BaseUv(i, 0) : _uv[2 * (i - _base)];

        public double V(int i) => i < _base ? BaseUv(i, 1) : _uv[(2 * (i - _base)) + 1];

        public Src SourceOf(int i) => i < _base ? _baseSource[i] : _source[i - _base];

        /// <summary>全部坐标（3 个一组，按编号）。</summary>
        public double[] XyzArray()
        {
            var r = new double[3 * Count];
            Array.Copy(_baseXyz, r, 3 * _base);
            _xyz.CopyTo(r, 3 * _base);
            return r;
        }

        /// <summary>全部来源（按编号）。</summary>
        public Src[] SourceArray()
        {
            var r = new Src[Count];
            Array.Copy(_baseSource, r, _base);
            _source.CopyTo(r, _base);
            return r;
        }

        private double BaseUv(int i, int k)
        {
            if (!_baseUvKnown[i])
            {
                (double u, double v) = card(_baseXyz[3 * i], _baseXyz[(3 * i) + 1], _baseXyz[(3 * i) + 2]);
                _baseUv[2 * i] = u;
                _baseUv[(2 * i) + 1] = v;
                _baseUvKnown[i] = true;
            }

            return _baseUv[(2 * i) + k];
        }
    }

    /// <summary>
    /// 分区：规范线段（各区域环吸附到公共顶点后去重，毫米）与每段左右两侧的格标签（组下标 g；底板独占格 = 组数；无 = −1），
    /// 各区域的环（偶奇判内用），各零件的轮廓线段索引（δ 用）。
    /// </summary>
    private sealed class Partition
    {
        public double[] Seg = [];          // 4 个数一段：ax ay bx by
        public int[] Left = [], Right = []; // 两侧格标签
        public SegGrid All = null!;        // 全部分区边（裁切、dmin）
        public SegGrid Band = null!;       // 非底板零件的轮廓（截面带）
        public RowIndex Regions = null!;   // 点所在的格
        public Dictionary<int, SegGrid> PartOutline = [];   // 零件键 → 轮廓（δ）
        public double MinX, MinY, MaxX, MaxY;
        public int Groups;                 // 组数（底板独占格的标签）
        public int[] PartKeyOfCell = [];   // 格标签 + 1 → 零件键（无为 −1）

        public int PartKey(int cell) => PartKeyOfCell[cell + 1];
    }

    /// <summary>零件键：组 g 的凸起 / 嵌色为 g，全部刻槽组为 <see cref="EngraveKey"/>。</summary>
    private const int EngraveKey = -2;

    /// <summary>均匀网格上的线段索引（格 0.25 mm）：包围盒内的候选、有界最近距离。</summary>
    private sealed class SegGrid
    {
        private const double Cell = 0.25;
        private readonly double[] _s;
        private readonly int[] _ids;
        private readonly Dictionary<long, List<int>> _cells = [];
        private readonly int[] _stamp;
        private int _tick;

        public SegGrid(double[] seg, IReadOnlyList<int> ids)
        {
            _s = seg;
            _ids = [.. ids];
            _stamp = new int[seg.Length / 4];
            foreach (int i in _ids)
            {
                double ax = seg[4 * i], ay = seg[(4 * i) + 1], bx = seg[(4 * i) + 2], by = seg[(4 * i) + 3];
                long x0 = C(Math.Min(ax, bx)), x1 = C(Math.Max(ax, bx)), y0 = C(Math.Min(ay, by)), y1 = C(Math.Max(ay, by));
                for (long x = x0; x <= x1; x++)
                {
                    for (long y = y0; y <= y1; y++)
                    {
                        if (!_cells.TryGetValue(Key(x, y), out List<int>? list))
                        {
                            _cells[Key(x, y)] = list = [];
                        }

                        list.Add(i);
                    }
                }
            }
        }

        public bool Empty => _ids.Length == 0;

        private static long C(double v) => (long)Math.Floor(v / Cell);

        private static long Key(long x, long y) => (x << 32) ^ (y & 0xffffffff);

        /// <summary>包围盒内（按格）的候选线段，升序、不重复。</summary>
        public void Candidates(double minX, double minY, double maxX, double maxY, List<int> result)
        {
            result.Clear();
            int tick = ++_tick;
            for (long x = C(minX); x <= C(maxX); x++)
            {
                for (long y = C(minY); y <= C(maxY); y++)
                {
                    if (_cells.TryGetValue(Key(x, y), out List<int>? list))
                    {
                        foreach (int i in list)
                        {
                            if (_stamp[i] != tick)
                            {
                                _stamp[i] = tick;
                                result.Add(i);
                            }
                        }
                    }
                }
            }

            Collections.StableSort.Sort(result);
        }

        /// <summary>点到线段集合的距离；不小于 <paramref name="bound"/> 时返回 +∞（有界查询）。精确：按格取完距离 ≤ bound 的全部线段。</summary>
        public double Distance(double px, double py, double bound, List<int> scratch)
        {
            if (Empty || !(bound > 0))
            {
                return double.PositiveInfinity;
            }

            Candidates(px - bound, py - bound, px + bound, py + bound, scratch);
            double best = double.PositiveInfinity;
            foreach (int i in scratch)
            {
                best = Math.Min(best, SegDist(_s, i, px, py));
            }

            return best < bound ? best : double.PositiveInfinity;
        }
    }

    private static double SegDist(double[] s, int i, double px, double py)
    {
        double ax = s[4 * i], ay = s[(4 * i) + 1], bx = s[(4 * i) + 2], by = s[(4 * i) + 3];
        double abx = bx - ax, aby = by - ay, ab2 = (abx * abx) + (aby * aby);
        double t = ab2 > 0 ? Math.Clamp((((px - ax) * abx) + ((py - ay) * aby)) / ab2, 0.0, 1.0) : 0;
        double dx = px - (ax + (t * abx)), dy = py - (ay + (t * aby));
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    /// <summary>按行分桶的区域环（偶奇判内，照 Clay <c>inside</c>〔PaintClay.hpp〕）：点所在的格标签。</summary>
    private sealed class RowIndex
    {
        private const double Row = 0.25;
        private readonly Dictionary<long, List<(double Ax, double Ay, double Bx, double By, int Region)>> _rows = [];
        private readonly int _regions;
        private readonly int _groups;
        private readonly int[] _regionCell;

        /// <param name="rings">（区域, 环点毫米）；区域 0..R−1。</param>
        /// <param name="regionCell">区域 → 格标签（组 g 或底板 = 组数）。</param>
        public RowIndex(List<(int Region, double[] Ring)> rings, int[] regionCell, int groups)
        {
            _regions = regionCell.Length;
            _regionCell = regionCell;
            _groups = groups;
            foreach ((int region, double[] ring) in rings)
            {
                int n = ring.Length / 2;
                for (int i = 0; i < n; i++)
                {
                    int j = (i + 1) % n;
                    double ax = ring[2 * i], ay = ring[(2 * i) + 1], bx = ring[2 * j], by = ring[(2 * j) + 1];
                    if (ay == by)
                    {
                        continue;
                    }

                    for (long y = R(Math.Min(ay, by)); y <= R(Math.Max(ay, by)); y++)
                    {
                        if (!_rows.TryGetValue(y, out var list))
                        {
                            _rows[y] = list = [];
                        }

                        list.Add((ax, ay, bx, by, region));
                    }
                }
            }
        }

        private static long R(double y) => (long)Math.Floor(y / Row);

        /// <summary>点所在的格：落在某组区域内为该组；否则在底板内为底板独占格；都不在为 −1。</summary>
        public int Cell(double px, double py)
        {
            if (!_rows.TryGetValue(R(py), out var list))
            {
                return -1;
            }

            Span<bool> odd = _regions <= 128 ? stackalloc bool[_regions] : new bool[_regions];
            foreach ((double ax, double ay, double bx, double by, int region) in list)
            {
                if ((ay > py) != (by > py) && px < (((bx - ax) * (py - ay)) / (by - ay)) + ax)
                {
                    odd[region] = !odd[region];
                }
            }

            int plate = -1;
            for (int r = 0; r < _regions; r++)
            {
                if (odd[r])
                {
                    if (_regionCell[r] < _groups)
                    {
                        return _regionCell[r];
                    }

                    plate = _regionCell[r];
                }
            }

            return plate;
        }
    }

    /// <summary>
    /// 由二维准备建分区：每个体积组区域与底板区域的环，顶点吸附到距离 ≤ 1 个整数单位（10 nm）的其他环线段上（共边的两区域因而由同一串线段围成），
    /// 去重成规范线段并按环的绕向（外环逆时针、孔顺时针，区域在左）记两侧标签；不在底板环上的线段两侧按中点判是否在底板内。
    /// </summary>
    private static Partition BuildPartition(DocumentDecal d, Plan2D plan)
    {
        int groups = d.Groups.Length;
        var regionRings = new List<(int Region, List<Point2> Ring)>();
        var regionCell = new List<int>();
        for (int g = 0; g < groups; g++)
        {
            if (DecalGroups.IsVolume(d.Groups[g].Effect) && plan.Groups[g] is { } set)
            {
                int region = regionCell.Count;
                regionCell.Add(g);
                foreach (Point2[] ring in Rings(set))
                {
                    regionRings.Add((region, [.. ring]));
                }
            }
        }

        if (plan.Plate is { } plate)
        {
            int region = regionCell.Count;
            regionCell.Add(groups);
            foreach (Point2[] ring in Rings(plate))
            {
                regionRings.Add((region, [.. ring]));
            }
        }

        Snap(regionRings);

        // 规范线段：端点按（X, Y）字典序，首次出现的次序编号。
        var index = new Dictionary<(Point2, Point2), int>();
        var segs = new List<(Point2 A, Point2 B)>();
        var leftSets = new List<List<int>>();
        var rightSets = new List<List<int>>();
        foreach ((int region, List<Point2> ring) in regionRings)
        {
            for (int i = 0; i < ring.Count; i++)
            {
                Point2 a = ring[i], b = ring[(i + 1) % ring.Count];
                if (a == b)
                {
                    continue;
                }

                bool forward = a.CompareTo(b) < 0;
                var key = forward ? (a, b) : (b, a);
                if (!index.TryGetValue(key, out int s))
                {
                    s = segs.Count;
                    index.Add(key, s);
                    segs.Add(key);
                    leftSets.Add([]);
                    rightSets.Add([]);
                }

                (forward ? leftSets : rightSets)[s].Add(region);
            }
        }

        var part = new Partition { Groups = groups };
        var rowRings = new List<(int, double[])>();
        foreach ((int region, List<Point2> ring) in regionRings)
        {
            var r = new double[ring.Count * 2];
            for (int i = 0; i < ring.Count; i++)
            {
                r[2 * i] = ring[i].X * Unit;
                r[(2 * i) + 1] = ring[i].Y * Unit;
            }

            rowRings.Add((region, r));
        }

        int[] cells = [.. regionCell];
        part.Regions = new RowIndex(rowRings, cells, groups);
        int plateRegion = plan.Plate is null ? -1 : cells.Length - 1;
        var plateOnly = plateRegion < 0 ? null : new RowIndex(rowRings.FindAll(x => x.Item1 == plateRegion), cells, groups);

        part.Seg = new double[segs.Count * 4];
        part.Left = new int[segs.Count];
        part.Right = new int[segs.Count];
        part.MinX = part.MinY = double.PositiveInfinity;
        part.MaxX = part.MaxY = double.NegativeInfinity;
        for (int s = 0; s < segs.Count; s++)
        {
            (Point2 a, Point2 b) = segs[s];
            double ax = a.X * Unit, ay = a.Y * Unit, bx = b.X * Unit, by = b.Y * Unit;
            part.Seg[4 * s] = ax;
            part.Seg[(4 * s) + 1] = ay;
            part.Seg[(4 * s) + 2] = bx;
            part.Seg[(4 * s) + 3] = by;
            part.MinX = Math.Min(part.MinX, Math.Min(ax, bx));
            part.MinY = Math.Min(part.MinY, Math.Min(ay, by));
            part.MaxX = Math.Max(part.MaxX, Math.Max(ax, bx));
            part.MaxY = Math.Max(part.MaxY, Math.Max(ay, by));
            bool onPlate = plateRegion >= 0 && (leftSets[s].Contains(plateRegion) || rightSets[s].Contains(plateRegion));
            bool inPlate = !onPlate && plateOnly is not null && plateOnly.Cell((ax + bx) / 2, (ay + by) / 2) == groups;
            part.Left[s] = SideCell(leftSets[s], cells, groups, inPlate);
            part.Right[s] = SideCell(rightSets[s], cells, groups, inPlate);
        }

        // 零件键：凸起 / 嵌色组 g → g；刻槽组 → EngraveKey；底板独占格与无 → −1。
        part.PartKeyOfCell = new int[groups + 2];
        part.PartKeyOfCell[0] = -1;
        for (int g = 0; g < groups; g++)
        {
            part.PartKeyOfCell[g + 1] = d.Groups[g].Effect == DecalGroups.Engrave ? EngraveKey : g;
        }

        part.PartKeyOfCell[groups + 1] = -1;
        var all = new List<int>();
        var band = new List<int>();
        var outline = new Dictionary<int, List<int>>();
        for (int s = 0; s < segs.Count; s++)
        {
            if (part.Left[s] == part.Right[s])
            {
                continue; // 两侧同一格（环自身来回的线段）：不分隔任何东西，不作分区边
            }

            all.Add(s);
            int kl = part.PartKey(part.Left[s]), kr = part.PartKey(part.Right[s]);
            if (kl != kr)
            {
                band.Add(s);
                foreach (int k in (ReadOnlySpan<int>)[kl, kr])
                {
                    if (k != -1)
                    {
                        if (!outline.TryGetValue(k, out List<int>? list))
                        {
                            outline[k] = list = [];
                        }

                        list.Add(s);
                    }
                }
            }
        }

        part.All = new SegGrid(part.Seg, all);
        part.Band = new SegGrid(part.Seg, band);
        foreach ((int k, List<int> list) in outline)
        {
            part.PartOutline[k] = new SegGrid(part.Seg, list);
        }

        return part;
    }

    // 一侧的格：有组区域为该组（组之间不相交，至多一个）；否则在底板上或内为底板独占格；否则无。
    private static int SideCell(List<int> regions, int[] cells, int groups, bool inPlate)
    {
        bool plate = inPlate;
        foreach (int r in regions)
        {
            if (cells[r] < groups)
            {
                return cells[r];
            }

            plate = true;
        }

        return plate ? groups : -1;
    }

    /// <summary>
    /// 顶点吸附：任一环顶点 v 到另一环线段 (a, b) 的距离 ≤ 1 个单位且投影落在线段内部时，把 v 插进该线段（整数精确判定，Int128）。
    /// 重复直到不再插入（至多 4 轮），去掉相邻重复点。顶点集合不变，所以各轮只把已有顶点插进线段。
    /// </summary>
    private static void Snap(List<(int Region, List<Point2> Ring)> rings)
    {
        for (int pass = 0; pass < 4; pass++)
        {
            var grid = new Dictionary<(long, long), List<(int Ring, int Seg)>>();
            for (int r = 0; r < rings.Count; r++)
            {
                List<Point2> ring = rings[r].Ring;
                for (int i = 0; i < ring.Count; i++)
                {
                    Point2 a = ring[i], b = ring[(i + 1) % ring.Count];
                    for (long x = Fl(Math.Min(a.X, b.X) - 1); x <= Fl(Math.Max(a.X, b.X) + 1); x++)
                    {
                        for (long y = Fl(Math.Min(a.Y, b.Y) - 1); y <= Fl(Math.Max(a.Y, b.Y) + 1); y++)
                        {
                            if (!grid.TryGetValue((x, y), out var list))
                            {
                                grid[(x, y)] = list = [];
                            }

                            list.Add((r, i));
                        }
                    }
                }
            }

            var inserts = new SortedDictionary<(int Ring, int Seg), List<(double T, Point2 P)>>();
            var vertices = new SortedSet<Point2>();
            var own = new List<HashSet<Point2>>(rings.Count);
            foreach ((int _, List<Point2> ring) in rings)
            {
                vertices.UnionWith(ring);
                own.Add([.. ring]);
            }

            foreach (Point2 v in vertices)
            {
                if (!grid.TryGetValue((Fl(v.X), Fl(v.Y)), out var list))
                {
                    continue;
                }

                foreach ((int r, int i) in list)
                {
                    List<Point2> ring = rings[r].Ring;
                    Point2 a = ring[i], b = ring[(i + 1) % ring.Count];
                    if (v == a || v == b || own[r].Contains(v))
                    {
                        continue; // 只吸附到别的环上：环自身的近点吸附会造出来回的 10 nm 尖刺（同一格在线段两侧）
                    }

                    Int128 abx = b.X - a.X, aby = b.Y - a.Y, avx = v.X - a.X, avy = v.Y - a.Y;
                    Int128 dot = (abx * avx) + (aby * avy), len2 = (abx * abx) + (aby * aby);
                    if (dot <= 0 || dot >= len2)
                    {
                        continue;
                    }

                    Int128 cross = (abx * avy) - (aby * avx);
                    if (cross * cross > len2)
                    {
                        continue;
                    }

                    if (!inserts.TryGetValue((r, i), out var at))
                    {
                        inserts[(r, i)] = at = [];
                    }

                    if (!at.Exists(x => x.P == v))
                    {
                        at.Add(((double)dot / (double)len2, v));
                    }
                }
            }

            if (inserts.Count == 0)
            {
                break;
            }

            var byRing = new Dictionary<int, List<(int Seg, List<(double T, Point2 P)> Pts)>>();
            foreach (KeyValuePair<(int Ring, int Seg), List<(double T, Point2 P)>> kv in inserts)
            {
                if (!byRing.TryGetValue(kv.Key.Ring, out var list))
                {
                    byRing[kv.Key.Ring] = list = [];
                }

                list.Add((kv.Key.Seg, kv.Value));
            }

            foreach ((int r, var list) in byRing)
            {
                List<Point2> ring = rings[r].Ring;
                var map = new Dictionary<int, List<(double T, Point2 P)>>();
                foreach ((int seg, var pts) in list)
                {
                    Collections.StableSort.Sort(pts, Comparer<(double T, Point2 P)>.Create((x, y) => x.T != y.T ? x.T.CompareTo(y.T) : x.P.CompareTo(y.P)));
                    map[seg] = pts;
                }

                var result = new List<Point2>(ring.Count + list.Count);
                for (int i = 0; i < ring.Count; i++)
                {
                    result.Add(ring[i]);
                    if (map.TryGetValue(i, out var pts))
                    {
                        foreach ((double _, Point2 p) in pts)
                        {
                            result.Add(p);
                        }
                    }
                }

                var clean = new List<Point2>(result.Count);
                foreach (Point2 p in result)
                {
                    if (clean.Count == 0 || clean[^1] != p)
                    {
                        clean.Add(p);
                    }
                }

                while (clean.Count > 1 && clean[0] == clean[^1])
                {
                    clean.RemoveAt(clean.Count - 1);
                }

                rings[r] = (rings[r].Region, clean);
            }
        }

        static long Fl(long v) => v >= 0 ? v / cellSize : ((v + 1) / cellSize) - 1;
    }

    private const long cellSize = 50000;

    /// <summary>覆盖网格：焊合点、三角形（3 个一组）、每个三角形的格标签与所属宿主面；各种计数。</summary>
    private sealed class Cover
    {
        public Weld W = null!;
        public List<int> Tri = [];
        public List<int> Cell = [];
        public List<int> Face = [];
        public bool[] Selected = [];          // 入选宿主面（法线来源）
        public bool[] Covered = [];           // 有覆盖三角形的宿主面
        public long Splits;
        public int Backfacing;
    }

    private readonly record struct Work(int A, int B, int C, int F, byte Vis, bool Wall);

    private const byte VisUnknown = 0, VisAll = 1;

    /// <summary>建覆盖网格（照 Clay <c>bake</c> 第 1–2 步与 <c>clip_leaves</c>，有三处改动）。</summary>
    private static Cover BuildCover(Ctx c)
    {
        Partition pt = c.Part;
        Host host = c.Host;
        var cover = new Cover { W = c.Weld, Selected = new bool[host.FaceCount], Covered = new bool[host.FaceCount] };
        Weld w = c.Weld;
        var mids = new Dictionary<(int, int), int>();
        var stack = new Stack<Work>();
        var output = new List<(Work T, int Cell)>();
        var leaves = new List<Work>();
        var scratch = new List<int>();
        long budget = DecalPainter.BudgetOverride ?? DecalPainter.SplitBudget;
        double[] tri9 = new double[9];
        double bbMinX = pt.MinX - 1, bbMinY = pt.MinY - 1, bbMaxX = pt.MaxX + 1, bbMaxY = pt.MaxY + 1;

        // 1 入选面：投影包围盒相交、n·d > 0 且 n·r < 0，可见性（遮挡网格）。
        // 局部路径只对候选面按升序循环，循环体不变；取消检查点按循环计数（全扫描时与原来相同）。
        int[]? candidates = c.Local?.SelectFaces(c.Frame!, bbMinX, bbMinY, bbMaxX, bbMaxY);
        int selectCount = candidates?.Length ?? host.FaceCount;
        int visited = 0;
        for (int i = 0; i < selectCount; i++)
        {
            visited++;
            if ((i & 0xFFF) == 0xFFF)
            {
                Checkpoint("cover-select", c.Cancel);
            }

            int f = candidates is null ? i : candidates[i];
            int a = host.Faces[3 * f], b = host.Faces[(3 * f) + 1], cc = host.Faces[(3 * f) + 2];
            double u0 = w.U(a), u1 = w.U(b), u2 = w.U(cc), v0 = w.V(a), v1 = w.V(b), v2 = w.V(cc);
            if (double.IsNaN(u0) || double.IsNaN(u1) || double.IsNaN(u2))
            {
                continue;
            }

            if (Math.Max(u0, Math.Max(u1, u2)) < bbMinX || Math.Min(u0, Math.Min(u1, u2)) > bbMaxX
                || Math.Max(v0, Math.Max(v1, v2)) < bbMinY || Math.Min(v0, Math.Min(v1, v2)) > bbMaxY)
            {
                continue;
            }

            if (!c.Facing(host, f))
            {
                // 背向（cos θ ≤ 0）：朝向视线或与视线平行（n·r ≤ 0，例如侧视的立面）而 n·d ≤ 0 被裁掉、投影（可退化成线段）碰到某个格的
                // 计 clipped-backfacing。n·r > 0 的面背对眼（封闭物体的背面），不是被裁掉的落点，不计。
                if (c.TowardEye(host, f) && Touches(pt, u0, v0, u1, v1, u2, v2, scratch))
                {
                    cover.Backfacing++;
                }

                continue;
            }

            byte vis = VisAll;
            if (c.Occlusion is not null)
            {
                Span<double> t = tri9;
                Fill(w, a, b, cc, t);
                if (c.Occlusion.ProveAllSeen(host.Part[f], host.Facet[f], t, c.OccScratch!))
                {
                    vis = VisAll;
                }
                else if (c.Occlusion.ProveHidden(t, c.OccScratch!))
                {
                    continue;
                }
                else
                {
                    vis = VisUnknown;
                }
            }

            cover.Selected[f] = true;
            stack.Push(new Work(a, b, cc, f, vis, false));
        }

        SelectVisitHook?.Invoke(host.FaceCount, selectCount, visited);

        int Mid(int a, int b, int f)
        {
            var k = (Math.Min(a, b), Math.Max(a, b));
            if (mids.TryGetValue(k, out int id))
            {
                return id;
            }

            if (++cover.Splits > budget)
            {
                throw new DecalDeriveException(DecalPainter.BudgetMessage, c.Decal.Key);
            }

            id = w.Id((w.X(a) + w.X(b)) * 0.5, (w.Y(a) + w.Y(b)) * 0.5, (w.Z(a) + w.Z(b)) * 0.5, Between(w.SourceOf(a), w.SourceOf(b), f, host));
            mids.Add(k, id);
            return id;
        }

        void Split(Work t)
        {
            int ab = Mid(t.A, t.B, t.F), bc = Mid(t.B, t.C, t.F), ca = Mid(t.C, t.A, t.F);
            byte vis = t.Vis;
            stack.Push(new Work(t.A, ab, ca, t.F, vis, t.Wall));
            stack.Push(new Work(t.B, bc, ab, t.F, vis, t.Wall));
            stack.Push(new Work(t.C, ca, bc, t.F, vis, t.Wall));
            stack.Push(new Work(ab, bc, ca, t.F, vis, t.Wall));
        }

        WallQuery? wallSet = null;
        var clip = new LeafClipper(c, cover, w, pt);
        var band = new BandRule(c, pt, w, scratch);
        var recheck = new List<int>();
        int popped = 0;
        void Run()
        {
            while (stack.Count > 0)
            {
                if ((++popped & 0xFFF) == 0)
                {
                    Checkpoint("cover-split", c.Cancel); // 每 4096 个三角形
                }

                Work t = stack.Pop();
                double u0 = w.U(t.A), u1 = w.U(t.B), u2 = w.U(t.C), v0 = w.V(t.A), v1 = w.V(t.B), v2 = w.V(t.C);
                double l = Math.Max(D2(u0, v0, u1, v1), Math.Max(D2(u1, v1, u2, v2), D2(u2, v2, u0, v0)));
                double l3 = Math.Max(D3(w, t.A, t.B), Math.Max(D3(w, t.B, t.C), D3(w, t.C, t.A)));
                double cu = (u0 + u1 + u2) / 3, cv = (v0 + v1 + v2) / 3;
                double dmin = pt.All.Distance(cu, cv, l + 1e-12, scratch);
                bool whole = dmin > l;
                int cell = whole ? pt.Regions.Cell(cu, cv) : 0;
                if (whole && cell < 0)
                {
                    continue; // 整片在轮廓外
                }

                if (t.Vis != VisAll)
                {
                    Span<double> tri = tri9;
                    Fill(w, t.A, t.B, t.C, tri);
                    if (c.Occlusion!.ProveAllSeen(host.Part[t.F], host.Facet[t.F], tri, c.OccScratch!))
                    {
                        t = t with { Vis = VisAll };
                    }
                    else if (c.Occlusion.ProveHidden(tri, c.OccScratch!))
                    {
                        continue;
                    }
                    else if (l3 > c.Eh)
                    {
                        Split(t);
                        continue;
                    }
                    else if (!c.Occlusion.PointSeen((w.X(t.A) + w.X(t.B) + w.X(t.C)) / 3, (w.Y(t.A) + w.Y(t.B) + w.Y(t.C)) / 3, (w.Z(t.A) + w.Z(t.B) + w.Z(t.C)) / 3, c.OccScratch!))
                    {
                        continue;
                    }
                    else
                    {
                        t = t with { Vis = VisAll };
                    }
                }

                bool coarseLeaf = false, carvedLeaf = false;
                if (!whole)
                {
                    if (l <= c.Eh)
                    {
                        leaves.Add(t);
                        continue;
                    }

                    switch (clip.Probe(t, out carvedLeaf))
                    {
                        case LeafClipper.LeafProbe.Split:
                            Split(t);
                            continue;
                        case LeafClipper.LeafProbe.Single:
                            cell = pt.Regions.Cell(cu, cv); // 同裁切器的重心判定（CentreRule）
                            if (cell < 0)
                            {
                                continue;
                            }

                            whole = true;
                            break;
                        default:
                            coarseLeaf = true;
                            break;
                    }
                }

                if (!c.P.Straight && l3 > c.Eh && band.Refine(t, l, l3, cu, cv))
                {
                    Split(t);
                    continue;
                }

                // 薄壁加密（刻槽 / 嵌色）：重心离候选面 < t + minWall + L 时三维边长 ≤ 0.1 mm。提前收的叶同样要满足（减面不放过薄壁加密）；
                // 候选面要等第一遍覆盖完才有，第一遍收下的刻槽叶在第二遍放回重判。
                // 查询半径按三维尺度：t·k_max + minWall + 三维最长边（≥ 重心到任一顶点的距离）。陡面上投影边长 L 小而三维边长大，
                // 按 L 取半径会漏掉落在叶一端附近的候选面。
                bool carved = whole ? c.Carved(cell) : carvedLeaf;
                if (wallSet is not null && l3 > 0.1 && carved
                    && wallSet.AnyWithin((w.X(t.A) + w.X(t.B) + w.X(t.C)) / 3, (w.Y(t.A) + w.Y(t.B) + w.Y(t.C)) / 3, (w.Z(t.A) + w.Z(t.B) + w.Z(t.C)) / 3,
                        (c.P.Depth * KMax) + c.P.MinWall + l3))
                {
                    Split(t);
                    continue;
                }

                if (whole)
                {
                    output.Add((t, cell));
                }
                else
                {
                    leaves.Add(t);
                    if (coarseLeaf && carved && wallSet is null)
                    {
                        recheck.Add(leaves.Count - 1);
                    }
                }
            }
        }

        Run();

        // 薄壁候选面要知道哪些面被本贴花覆盖：第一遍后取，再把刻槽 / 嵌色三角形放回细分。minWall = 0 时不建（不加密、不限深）。
        // 只在旧机制开关 WallClamp 打开时建；缺省不建，深度不按最小厚度限（候选面为空，限深与底面再加密都不做）。
        if (WallClamp && c.HasCarve && c.P.MinWall > 0)
        {
            foreach ((Work t, int _) in output)
            {
                cover.Covered[t.F] = true;
            }

            foreach (Work t in leaves)
            {
                cover.Covered[t.F] = true;
            }

            wallSet = c.Local is null ? c.WallSet(cover.Covered) : c.Local.Walls(cover.Covered, c.Dir); // 局部路径
            c.Walls = wallSet;
            if (!wallSet.IsEmpty)
            {
                var again = new List<(Work, int)>();
                foreach ((Work t, int cell) in output)
                {
                    if (c.Carved(cell))
                    {
                        stack.Push(t);
                    }
                    else
                    {
                        again.Add((t, cell));
                    }
                }

                output.Clear();
                output.AddRange(again);
                if (recheck.Count > 0)
                {
                    var keep = new List<Work>(leaves.Count);
                    int r = 0;
                    for (int i = 0; i < leaves.Count; i++)
                    {
                        if (r < recheck.Count && recheck[r] == i)
                        {
                            stack.Push(leaves[i]);
                            r++;
                        }
                        else
                        {
                            keep.Add(leaves[i]);
                        }
                    }

                    leaves.Clear();
                    leaves.AddRange(keep);
                }

                Run();
            }
        }

        var ring = new List<int>();
        void EdgePoints(int a, int b)
        {
            if (!mids.TryGetValue((Math.Min(a, b), Math.Max(a, b)), out int m))
            {
                return;
            }

            EdgePoints(a, m);
            ring.Add(m);
            EdgePoints(m, b);
        }

        void Window(Work t)
        {
            ring.Clear();
            ring.Add(t.A);
            EdgePoints(t.A, t.B);
            ring.Add(t.B);
            EdgePoints(t.B, t.C);
            ring.Add(t.C);
            EdgePoints(t.C, t.A);
        }

        void Emit(int a, int b, int cc, int cell, int f)
        {
            cover.Tri.Add(a);
            cover.Tri.Add(b);
            cover.Tri.Add(cc);
            cover.Cell.Add(cell);
            cover.Face.Add(f);
        }

        void Fan(Work t, int cell)
        {
            Window(t);
            if (ring.Count == 3)
            {
                Emit(t.A, t.B, t.C, cell, t.F);
                return;
            }

            int centre = w.Id((w.X(t.A) + w.X(t.B) + w.X(t.C)) / 3, (w.Y(t.A) + w.Y(t.B) + w.Y(t.C)) / 3, (w.Z(t.A) + w.Z(t.B) + w.Z(t.C)) / 3, Src.OfFace(t.F));
            for (int i = 0; i < ring.Count; i++)
            {
                Emit(ring[i], ring[(i + 1) % ring.Count], centre, cell, t.F);
            }
        }

        foreach ((Work t, int cell) in output)
        {
            Fan(t, cell);
        }

        int clipped = 0;
        foreach (Work t in leaves)
        {
            if ((++clipped & 0xFFF) == 0)
            {
                Checkpoint("cover-clip", c.Cancel); // 每 4096 叶
            }

            Window(t);
            clip.Clip(t, ring, Fan);
        }

        for (int i = 0; i < cover.Face.Count; i++)
        {
            cover.Covered[cover.Face[i]] = true;
        }

        return cover;
    }

    /// <summary>
    /// 截面带加密：取代固定的 max(w/8, ε_h)。δ 为到截面带轮廓（<see cref="Partition.Band"/>）的距离，三角形覆盖的 δ 区间取 [δc − L, δc + L]
    /// （δ 是 1-Lipschitz 的，L 为投影最长边）；三维边长与下面的边长比，下限 ε_h。圆角：截面为椭圆弧 δ = w(1 − cos θ)、高 = h·sin θ，
    /// 角步长 Δθ = 2·arccos(1 − τ / max(w, h))，区间下端所在的 [δ_k, δ_{k+1}) 定边长。倒角：带内边长 w/2；跨 δ = w 折点的三角形边长取 4τw/h，不超过 w/2。
    /// 另加按误差的复核：δ 在轮廓中轴与凹角处不线性，所以在三个顶点、三条边中点与重心处求截面高 h·e(δ)（轮廓外取负号），
    /// 中点与重心处和顶点线性插值之差 &gt; τ 也细分（下限 ε_h）。h 取本贴花用得到的最大截面高，不乘 k。
    /// </summary>
    private sealed class BandRule
    {
        private readonly Ctx _c;
        private readonly Partition _pt;
        private readonly Weld _w;
        private readonly List<int> _scratch;
        private readonly double _width, _amp, _tau, _step;
        private readonly bool _chamfer;

        public BandRule(Ctx c, Partition pt, Weld w, List<int> scratch)
        {
            _c = c;
            _pt = pt;
            _w = w;
            _scratch = scratch;
            SolidParams p = c.P;
            _width = p.Width;
            _amp = Math.Max(p.Flat ? p.Drop : p.Height, c.HasCarve ? p.Depth : 0);
            _tau = Tau;
            _chamfer = p.Profile == "chamfer";
            double m = Math.Max(_width, _amp);
            _step = _tau >= m ? Math.PI / 2 : Math.Min(Math.PI / 2, 2 * Math.Acos(1 - (_tau / m)));
        }

        /// <summary>须细分（调用方已判非直边且三维边长 &gt; ε_h）。</summary>
        public bool Refine(Work t, double l, double l3, double cu, double cv)
        {
            if (_pt.Band.Empty || !(_width > 0))
            {
                return false;
            }

            double dc = _pt.Band.Distance(cu, cv, _width + l, _scratch);
            if (!(dc < _width + l))
            {
                return false;
            }

            if (l3 > Edge(Math.Max(0, dc - l), dc + l))
            {
                return true;
            }

            return _amp > 0 && Error(t) > _tau;
        }

        private double Edge(double lo, double hi)
        {
            double eh = _c.Eh;
            if (_chamfer)
            {
                double half = _width / 2;
                return lo < _width && hi >= _width ? Math.Max(eh, Math.Min(half, 4 * _tau * _width / Math.Max(_amp, 1e-9))) : Math.Max(eh, half);
            }

            double theta = Math.Acos(Math.Clamp(1 - (lo / _width), -1, 1));
            double k = Math.Floor(theta / _step);
            double band = _width * (Math.Cos(k * _step) - Math.Cos((k + 1) * _step));
            return Math.Max(eh, band);
        }

        private double Error(Work t)
        {
            double u0 = _w.U(t.A), v0 = _w.V(t.A), u1 = _w.U(t.B), v1 = _w.V(t.B), u2 = _w.U(t.C), v2 = _w.V(t.C);
            double e0 = H(u0, v0), e1 = H(u1, v1), e2 = H(u2, v2);
            double err = Math.Abs(H((u0 + u1) / 2, (v0 + v1) / 2) - ((e0 + e1) / 2));
            err = Math.Max(err, Math.Abs(H((u1 + u2) / 2, (v1 + v2) / 2) - ((e1 + e2) / 2)));
            err = Math.Max(err, Math.Abs(H((u2 + u0) / 2, (v2 + v0) / 2) - ((e2 + e0) / 2)));
            err = Math.Max(err, Math.Abs(H((u0 + u1 + u2) / 3, (v0 + v1 + v2) / 3) - ((e0 + e1 + e2) / 3)));
            return err * _amp;
        }

        // 带符号的截面 e(δ)：轮廓内（落在有零件键的格里）为正，外为负。
        private double H(double u, double v)
        {
            double d = _pt.Band.Distance(u, v, _width, _scratch);
            double e = double.IsPositiveInfinity(d) ? 1 : _c.P.E(d);
            int cell = _pt.Regions.Cell(u, v);
            return cell >= 0 && _pt.PartKey(cell) != -1 ? e : -e;
        }
    }

    /// <summary>卡片平面三角形（可退化）碰到某个格：顶点或重心在格内，或某条边与分区线段相交。</summary>
    private static bool Touches(Partition pt, double u0, double v0, double u1, double v1, double u2, double v2, List<int> scratch)
    {
        if (pt.Regions.Cell(u0, v0) >= 0 || pt.Regions.Cell(u1, v1) >= 0 || pt.Regions.Cell(u2, v2) >= 0 || pt.Regions.Cell((u0 + u1 + u2) / 3, (v0 + v1 + v2) / 3) >= 0)
        {
            return true;
        }

        pt.All.Candidates(Math.Min(u0, Math.Min(u1, u2)), Math.Min(v0, Math.Min(v1, v2)), Math.Max(u0, Math.Max(u1, u2)), Math.Max(v0, Math.Max(v1, v2)), scratch);
        foreach (int s in scratch)
        {
            double ax = pt.Seg[4 * s], ay = pt.Seg[(4 * s) + 1], bx = pt.Seg[(4 * s) + 2], by = pt.Seg[(4 * s) + 3];
            if (Crosses(ax, ay, bx, by, u0, v0, u1, v1) || Crosses(ax, ay, bx, by, u1, v1, u2, v2) || Crosses(ax, ay, bx, by, u2, v2, u0, v0))
            {
                return true;
            }
        }

        return false;

        static bool Crosses(double ax, double ay, double bx, double by, double cx, double cy, double dx, double dy)
        {
            double d1 = Cross2(ax, ay, bx, by, cx, cy), d2 = Cross2(ax, ay, bx, by, dx, dy), d3 = Cross2(cx, cy, dx, dy, ax, ay), d4 = Cross2(cx, cy, dx, dy, bx, by);
            return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
        }
    }

    /// <summary>两点中点的来源：都在同一宿主边上 → 该边；否则所在宿主面内部。</summary>
    private static Src Between(Src a, Src b, int f, Host host)
    {
        int x = host.Faces[3 * f], y = host.Faces[(3 * f) + 1], z = host.Faces[(3 * f) + 2];
        foreach ((int p, int q) in (ReadOnlySpan<(int, int)>)[(x, y), (y, z), (z, x)])
        {
            if (a.OnEdge(p, q) && b.OnEdge(p, q))
            {
                return Src.OfEdge(p, q);
            }
        }

        return Src.OfFace(f);
    }

    private static void Fill(Weld w, int a, int b, int c, Span<double> t)
    {
        t[0] = w.X(a);
        t[1] = w.Y(a);
        t[2] = w.Z(a);
        t[3] = w.X(b);
        t[4] = w.Y(b);
        t[5] = w.Z(b);
        t[6] = w.X(c);
        t[7] = w.Y(c);
        t[8] = w.Z(c);
    }

    private static double D2(double ax, double ay, double bx, double by) => Math.Sqrt(((ax - bx) * (ax - bx)) + ((ay - by) * (ay - by)));

    private static double D3(Weld w, int a, int b)
    {
        double dx = w.X(a) - w.X(b), dy = w.Y(a) - w.Y(b), dz = w.Z(a) - w.Z(b);
        return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
    }

    private static double Cross2(double ox, double oy, double ax, double ay, double bx, double by) => ((ax - ox) * (by - oy)) - ((ay - oy) * (bx - ox));
}
