using System;
using System.Collections.Generic;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Session;

namespace SlicerNet.Core.Paint;

/// <summary>
/// 一个贴花的投影：物体坐标 p 的齐次图形坐标 h = M·[p; 1]（行 0、1、3），h.w ≤ 0 为不可投影；卡片平面坐标（毫米，乘 L⁻¹ 之前）
/// 由行 (U, V, W) 给出；深度 δ(p) = d·(E − p)。
/// </summary>
internal sealed class DecalFrame(double[] m0, double[] m1, double[] m3, double[] cardU, double[] cardV, DecalVec dir, DecalVec eye, bool perspective)
{
    /// <summary>由表面指向眼的单位向量。</summary>
    public DecalVec Dir { get; } = dir;

    /// <summary>眼（平行时为沿 d 的远点）。</summary>
    public DecalVec Eye { get; } = eye;

    /// <summary>透视。</summary>
    public bool Perspective { get; } = perspective;

    private static double Row(double[] r, double x, double y, double z) => (((r[0] * x) + (r[1] * y)) + (r[2] * z)) + r[3];

    /// <summary>图形坐标；h.w ≤ 0 时 false。</summary>
    public bool Graphic(double x, double y, double z, out double gx, out double gy)
    {
        double w = Row(m3, x, y, z);
        if (!(w > 0))
        {
            gx = gy = 0;
            return false;
        }

        gx = Row(m0, x, y, z) / w;
        gy = Row(m1, x, y, z) / w;
        return true;
    }

    /// <summary>卡片平面坐标（毫米）；h.w ≤ 0 时 false。</summary>
    public bool Card(double x, double y, double z, out double qx, out double qy)
    {
        double w = Row(m3, x, y, z);
        if (!(w > 0))
        {
            qx = qy = 0;
            return false;
        }

        qx = Row(cardU, x, y, z) / w;
        qy = Row(cardV, x, y, z) / w;
        return true;
    }

    /// <summary>齐次分量 h.w（行 3）：卡片坐标 = (U·p, V·p) / h.w；平行投影时为常数。</summary>
    public double Weight(double x, double y, double z) => Row(m3, x, y, z);

    /// <summary>深度 d·(E − p)。</summary>
    public double Depth(double x, double y, double z) => (Dir.X * (Eye.X - x)) + ((Dir.Y * (Eye.Y - y)) + (Dir.Z * (Eye.Z - z)));
}

/// <summary>
/// 遮挡网格（每个贴花建一次，物体级共用、只读）：遮挡体为全部宿主零件的全部三角形（物体坐标 binary64）。三顶点都可投影的三角形若投影包围盒与
/// 掩码包围盒的并相交，按投影包围盒登记进均匀网格（每轴 ≤ 512 格），同记卡片平面坐标与深度区间；有顶点不可投影的进"总是检查"表。
/// 点可见性：取点投影所在格的候选与"总是检查"表逐个做 binary64 Möller–Trumbore（射线起点离表面 0.01 mm，透视时只计眼之前的交点）。
/// 射线在图形坐标里退化为一点，所以按格取候选是完备的。查询的临时数组在 <see cref="Scratch"/> 里，各线程各用一份。
/// </summary>
internal sealed class DecalOcclusion
{
    /// <summary>射线起点离表面的距离（mm）〔Neotko GLGizmoPainterBase.cpp 4313〕。</summary>
    public const double RayOffset = 0.01;

    /// <summary>分离判断的容差（mm，卡片平面）。</summary>
    public const double Tau = 1e-5;

    private readonly DecalFrame _frame;

    // 每个遮挡三角形：零件、原始面、物体坐标 9 个、卡片平面坐标 6 个、深度区间。
    private readonly List<int> _part = [], _facet = [];
    private readonly List<double> _xyz = [], _card = [];
    private readonly List<double> _depthMin = [], _depthMax = [];
    private readonly List<int> _always = [];
    private readonly List<bool> _valid = [];

    private readonly double _minX, _minY, _maxX, _maxY;
    private readonly int _nx = 1, _ny = 1;
    private readonly double _invCw, _invCh;
    private readonly int[] _cellStart = [0, 0];
    private readonly int[] _cellItems = [];

    /// <summary>
    /// 建网格：<paramref name="hosts"/> 为各宿主零件（单精度网格顶点、三角形、零件变换 P_k，作用于顶点得物体坐标），
    /// <paramref name="maskBounds"/> 为各组掩码包围盒的并（图形坐标）。
    /// </summary>
    public DecalOcclusion(DecalFrame frame, IReadOnlyList<(float[] Vertices, int[] Triangles, Affine34 Transform)> hosts, (double MinX, double MinY, double MaxX, double MaxY) maskBounds)
        : this(frame, hosts, maskBounds, static (self, h, boxes) => self.RegisterAll(h, boxes), default)
    {
    }

    /// <summary>
    /// 同上，只看给定的候选面（局部路径）：<paramref name="faces"/> 为（零件, 原面），按（零件, 原面）升序、不重复，
    /// 须包含原构造会登记的全部面。次序与原来逐零件逐面的次序一致，登记序号与网格格数都与原构造相同。每 4096 个候选面一个取消检查点（<c>local-occlusion</c>）。
    /// </summary>
    public DecalOcclusion(DecalFrame frame, IReadOnlyList<(float[] Vertices, int[] Triangles, Affine34 Transform)> hosts, (double MinX, double MinY, double MaxX, double MaxY) maskBounds,
        IReadOnlyList<(int Part, int Facet)> faces, System.Threading.CancellationToken cancel)
        : this(frame, hosts, maskBounds, (self, h, boxes) => self.RegisterFaces(h, faces, boxes, cancel), cancel)
    {
    }

    private DecalOcclusion(DecalFrame frame, IReadOnlyList<(float[] Vertices, int[] Triangles, Affine34 Transform)> hosts, (double MinX, double MinY, double MaxX, double MaxY) maskBounds,
        Action<DecalOcclusion, IReadOnlyList<(float[] Vertices, int[] Triangles, Affine34 Transform)>, List<(double MinX, double MinY, double MaxX, double MaxY)>> register,
        System.Threading.CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(hosts);
        _frame = frame;
        (_minX, _minY, _maxX, _maxY) = maskBounds;
        var boxes = new List<(double MinX, double MinY, double MaxX, double MaxY)>();
        register(this, hosts, boxes);

        // 网格：取法同 PolygonMask2D（约每项一格、形状随包围盒、每轴至多 512 格）。
        int registered = boxes.Count - _always.Count;
        double w = Math.Max(_maxX - _minX, 1e-6), h = Math.Max(_maxY - _minY, 1e-6);
        if (registered > 0)
        {
            _nx = Math.Clamp((int)Math.Ceiling(Math.Sqrt(registered * w / h)), 1, 512);
            _ny = Math.Clamp((int)Math.Ceiling(Math.Sqrt(registered * h / w)), 1, 512);
        }

        _invCw = _nx / w;
        _invCh = _ny / h;
        var counts = new int[(_nx * _ny) + 1];
        for (int pass = 0; pass < 2; pass++)
        {
            int[]? fill = pass == 1 ? counts[..^1] : null;
            if (pass == 1)
            {
                _cellItems = new int[counts[^1]];
            }

            for (int id = 0; id < boxes.Count; id++)
            {
                if ((id & 0xFFF) == 0xFFF)
                {
                    cancel.ThrowIfCancellationRequested(); // 同下，覆盖不可投影的空盒
                }

                (double bx0, double by0, double bx1, double by1) = boxes[id];
                if (bx1 < bx0)
                {
                    continue;
                }

                CellRange(bx0, by0, bx1, by1, out int c0, out int r0, out int c1, out int r1);
                for (int r = r0; r <= r1; r++)
                {
                    // 局部构造每行查一次取消；原构造传入的令牌不可取消，行为不变。
                    cancel.ThrowIfCancellationRequested();
                    for (int c = c0; c <= c1; c++)
                    {
                        int cell = (r * _nx) + c;
                        if (fill is null)
                        {
                            counts[cell + 1]++;
                        }
                        else
                        {
                            _cellItems[fill[cell]++] = id;
                        }
                    }
                }
            }

            if (pass == 0)
            {
                for (int cell = 0; cell < _nx * _ny; cell++)
                {
                    counts[cell + 1] += counts[cell];
                }
            }
        }

        _cellStart = counts;
    }

    /// <summary>原构造（全扫描）：逐零件逐面。</summary>
    private void RegisterAll(IReadOnlyList<(float[] Vertices, int[] Triangles, Affine34 Transform)> hosts, List<(double MinX, double MinY, double MaxX, double MaxY)> boxes)
    {
        for (int k = 0; k < hosts.Count; k++)
        {
            (float[] v, int[] t, Affine34 p) = hosts[k];
            int nv = v.Length / 3;
            var obj = new double[nv * 3];
            var gv = new double[nv * 2];
            var qv = new double[nv * 2];
            var ok = new bool[nv];
            var depth = new double[nv];
            for (int i = 0; i < nv; i++)
            {
                (double x, double y, double z) = p.Apply(v[i * 3], v[(i * 3) + 1], v[(i * 3) + 2]);
                obj[i * 3] = x;
                obj[(i * 3) + 1] = y;
                obj[(i * 3) + 2] = z;
                ok[i] = _frame.Graphic(x, y, z, out gv[i * 2], out gv[(i * 2) + 1]) && _frame.Card(x, y, z, out qv[i * 2], out qv[(i * 2) + 1]);
                depth[i] = _frame.Depth(x, y, z);
            }

            for (int f = 0; f < t.Length / 3; f++)
            {
                Register(k, f, t[f * 3], t[(f * 3) + 1], t[(f * 3) + 2], obj, gv, qv, ok, depth, boxes);
            }
        }
    }

    /// <summary>局部路径：只处理候选面，每个顶点按原构造的同一算式现算（结果是顶点的确定函数）。</summary>
    private void RegisterFaces(IReadOnlyList<(float[] Vertices, int[] Triangles, Affine34 Transform)> hosts, IReadOnlyList<(int Part, int Facet)> faces, List<(double MinX, double MinY, double MaxX, double MaxY)> boxes,
        System.Threading.CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(faces);
        var obj = new double[9];
        var gv = new double[6];
        var qv = new double[6];
        var ok = new bool[3];
        var depth = new double[3];
        for (int n = 0; n < faces.Count; n++)
        {
            if ((n & 0xFFF) == 0xFFF)
            {
                DecalSolid.Checkpoint("local-occlusion", cancel);
            }

            (int k, int f) = faces[n];
            (float[] v, int[] t, Affine34 p) = hosts[k];
            for (int j = 0; j < 3; j++)
            {
                int i = t[(f * 3) + j];
                (double x, double y, double z) = p.Apply(v[i * 3], v[(i * 3) + 1], v[(i * 3) + 2]);
                obj[j * 3] = x;
                obj[(j * 3) + 1] = y;
                obj[(j * 3) + 2] = z;
                gv[j * 2] = gv[(j * 2) + 1] = qv[j * 2] = qv[(j * 2) + 1] = 0;
                ok[j] = _frame.Graphic(x, y, z, out gv[j * 2], out gv[(j * 2) + 1]) && _frame.Card(x, y, z, out qv[j * 2], out qv[(j * 2) + 1]);
                depth[j] = _frame.Depth(x, y, z);
            }

            Register(k, f, 0, 1, 2, obj, gv, qv, ok, depth, boxes);
        }
    }

    /// <summary>一个遮挡三角形（零件 k 的原面 f，顶点 a、b、c 为各数组的下标）：登记判定与记录（原构造原样搬来）。</summary>
    private void Register(int k, int f, int a, int b, int c, double[] obj, double[] gv, double[] qv, bool[] ok, double[] depth, List<(double MinX, double MinY, double MaxX, double MaxY)> boxes)
    {
        bool valid = ok[a] && ok[b] && ok[c];
        double bminX = 0, bminY = 0, bmaxX = 0, bmaxY = 0;
        if (valid)
        {
            bminX = Math.Min(gv[a * 2], Math.Min(gv[b * 2], gv[c * 2]));
            bmaxX = Math.Max(gv[a * 2], Math.Max(gv[b * 2], gv[c * 2]));
            bminY = Math.Min(gv[(a * 2) + 1], Math.Min(gv[(b * 2) + 1], gv[(c * 2) + 1]));
            bmaxY = Math.Max(gv[(a * 2) + 1], Math.Max(gv[(b * 2) + 1], gv[(c * 2) + 1]));

            // 只登记投影包围盒与掩码包围盒的并相交的（含边界，外扩一点吸收末位舍入）。
            double pad = 1e-9 * (1 + Math.Max(Math.Abs(bminX), Math.Max(Math.Abs(bmaxX), Math.Max(Math.Abs(bminY), Math.Abs(bmaxY)))));
            bminX -= pad;
            bminY -= pad;
            bmaxX += pad;
            bmaxY += pad;
            if (bmaxX < _minX || bminX > _maxX || bmaxY < _minY || bminY > _maxY)
            {
                return;
            }
        }

        int id = _part.Count;
        _part.Add(k);
        _facet.Add(f);
        foreach (int vi in (ReadOnlySpan<int>)[a, b, c])
        {
            _xyz.Add(obj[vi * 3]);
            _xyz.Add(obj[(vi * 3) + 1]);
            _xyz.Add(obj[(vi * 3) + 2]);
            _card.Add(qv[vi * 2]);
            _card.Add(qv[(vi * 2) + 1]);
        }

        _depthMin.Add(Math.Min(depth[a], Math.Min(depth[b], depth[c])));
        _depthMax.Add(Math.Max(depth[a], Math.Max(depth[b], depth[c])));
        _valid.Add(valid);
        if (valid)
        {
            boxes.Add((bminX, bminY, bmaxX, bmaxY));
        }
        else
        {
            _always.Add(id);
            boxes.Add((0, 0, -1, -1));
        }
    }

    /// <summary>（测试用）登记表与网格的规范摘要。两条路径的遮挡网格逐项相同当且仅当摘要相同。</summary>
    internal string StateDigest()
    {
        using var h = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        void I(long v) => h.AppendData(BitConverter.GetBytes(v));
        void D(double v) => I(BitConverter.DoubleToInt64Bits(v));
        I(_part.Count);
        for (int i = 0; i < _part.Count; i++)
        {
            I(_part[i]);
            I(_facet[i]);
            for (int k = 0; k < 9; k++)
            {
                D(_xyz[(9 * i) + k]);
            }

            for (int k = 0; k < 6; k++)
            {
                D(_card[(6 * i) + k]);
            }

            D(_depthMin[i]);
            D(_depthMax[i]);
            I(_valid[i] ? 1 : 0);
        }

        I(_always.Count);
        foreach (int a in _always)
        {
            I(a);
        }

        D(_minX);
        D(_minY);
        D(_maxX);
        D(_maxY);
        I(_nx);
        I(_ny);
        D(_invCw);
        D(_invCh);
        I(_cellStart.Length);
        foreach (int v in _cellStart)
        {
            I(v);
        }

        I(_cellItems.Length);
        foreach (int v in _cellItems)
        {
            I(v);
        }

        return Convert.ToHexStringLower(h.GetHashAndReset());
    }

    /// <summary>遮挡三角形数（登记的与总是检查的）。</summary>
    public int Count => _part.Count;

    /// <summary>总是检查的遮挡三角形数（有顶点不可投影）。</summary>
    public int AlwaysCount => _always.Count;

    /// <summary>投影。</summary>
    public DecalFrame Frame => _frame;

    /// <summary>查询用的临时数组（去重戳），一个线程一份。</summary>
    internal sealed class Scratch(int count)
    {
        internal readonly int[] Stamp = new int[count];
        internal int Tick;
        internal readonly List<int> Hits = [];
        internal readonly List<int> Common = [];
    }

    /// <summary>新建一份查询临时数组。</summary>
    public Scratch NewScratch() => new(Count);

    private int ColOf(double x) => Math.Clamp((int)Math.Clamp((x - _minX) * _invCw, -1.0, _nx), 0, _nx - 1);

    private int RowOf(double y) => Math.Clamp((int)Math.Clamp((y - _minY) * _invCh, -1.0, _ny), 0, _ny - 1);

    private void CellRange(double minX, double minY, double maxX, double maxY, out int c0, out int r0, out int c1, out int r1)
    {
        c0 = ColOf(minX);
        c1 = ColOf(maxX);
        r0 = RowOf(minY);
        r1 = RowOf(maxY);
    }

    // ---- 点可见性 ----

    /// <summary>物体坐标点被眼看见（任一交点即被挡）。</summary>
    public bool PointSeen(double x, double y, double z, Scratch scratch)
    {
        ArgumentNullException.ThrowIfNull(scratch);
        Hits(x, y, z, scratch, firstOnly: true);
        return scratch.Hits.Count == 0;
    }

    // 射线：透视指向眼的位置、只计眼之前；平行沿 +d。交到的遮挡三角形记进 scratch.Hits（firstOnly 时找到一个就停）。
    private void Hits(double x, double y, double z, Scratch s, bool firstOnly)
    {
        s.Hits.Clear();
        double dx, dy, dz, maxDist;
        if (_frame.Perspective)
        {
            dx = _frame.Eye.X - x;
            dy = _frame.Eye.Y - y;
            dz = _frame.Eye.Z - z;
            maxDist = Math.Sqrt((dx * dx) + ((dy * dy) + (dz * dz)));
            if (!(maxDist > 0))
            {
                return;
            }

            dx /= maxDist;
            dy /= maxDist;
            dz /= maxDist;
        }
        else
        {
            (dx, dy, dz) = (_frame.Dir.X, _frame.Dir.Y, _frame.Dir.Z);
            maxDist = double.PositiveInfinity;
        }

        double ox = x + (dx * RayOffset), oy = y + (dy * RayOffset), oz = z + (dz * RayOffset);
        foreach (int id in _always)
        {
            if (RayHits(id, ox, oy, oz, dx, dy, dz, maxDist))
            {
                s.Hits.Add(id);
                if (firstOnly)
                {
                    return;
                }
            }
        }

        if (!_frame.Graphic(x, y, z, out double gx, out double gy))
        {
            return; // 点在眼后：它到眼的线段整个在 w ≤ 0 一侧，只有总是检查的三角形可能挡住
        }

        int cell = (RowOf(gy) * _nx) + ColOf(gx);
        for (int k = _cellStart[cell]; k < _cellStart[cell + 1]; k++)
        {
            int id = _cellItems[k];
            if (RayHits(id, ox, oy, oz, dx, dy, dz, maxDist))
            {
                s.Hits.Add(id);
                if (firstOnly)
                {
                    return;
                }
            }
        }
    }

    // binary64 Möller–Trumbore；交点距离 t（方向为单位向量）须 &gt; 0 且 &lt; maxDist。
    private bool RayHits(int id, double ox, double oy, double oz, double dx, double dy, double dz, double maxDist)
    {
        int b = id * 9;
        double ax = _xyz[b], ay = _xyz[b + 1], az = _xyz[b + 2];
        double e1x = _xyz[b + 3] - ax, e1y = _xyz[b + 4] - ay, e1z = _xyz[b + 5] - az;
        double e2x = _xyz[b + 6] - ax, e2y = _xyz[b + 7] - ay, e2z = _xyz[b + 8] - az;
        double px = (dy * e2z) - (dz * e2y), py = (dz * e2x) - (dx * e2z), pz = (dx * e2y) - (dy * e2x);
        double det = (e1x * px) + (e1y * py) + (e1z * pz);
        if (det == 0 || !double.IsFinite(det))
        {
            return false;
        }

        double inv = 1.0 / det;
        double tx = ox - ax, ty = oy - ay, tz = oz - az;
        double u = ((tx * px) + (ty * py) + (tz * pz)) * inv;
        if (u < 0 || u > 1)
        {
            return false;
        }

        double qx = (ty * e1z) - (tz * e1y), qy = (tz * e1x) - (tx * e1z), qz = (tx * e1y) - (ty * e1x);
        double v = ((dx * qx) + (dy * qy) + (dz * qz)) * inv;
        if (v < 0 || u + v > 1)
        {
            return false;
        }

        double t = ((e2x * qx) + (e2y * qy) + (e2z * qz)) * inv;
        return t > 0 && t < maxDist;
    }

    // ---- 三角形可见性 ----

    /// <summary>
    /// 证明三角形 T（物体坐标，<paramref name="part"/> 的原始面 <paramref name="facet"/> 内）全见：遮挡候选（排除 T 所属原始面）
    /// 每一个都 (a) 在卡片平面里与 T 的投影分离（间隙 ≥ −τ）或 (b) 整个在 T 之后。T 或候选有顶点不可投影时不能证明。
    /// </summary>
    public bool ProveAllSeen(int part, int facet, ReadOnlySpan<double> t, Scratch s)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (_always.Count > 0)
        {
            return false;
        }

        Span<double> tg = stackalloc double[6];
        Span<double> tq = stackalloc double[6];
        double tDepthMax = double.NegativeInfinity;
        for (int i = 0; i < 3; i++)
        {
            double x = t[i * 3], y = t[(i * 3) + 1], z = t[(i * 3) + 2];
            if (!_frame.Graphic(x, y, z, out tg[i * 2], out tg[(i * 2) + 1]) || !_frame.Card(x, y, z, out tq[i * 2], out tq[(i * 2) + 1]))
            {
                return false;
            }

            tDepthMax = Math.Max(tDepthMax, _frame.Depth(x, y, z));
        }

        double minX = Math.Min(tg[0], Math.Min(tg[2], tg[4])), maxX = Math.Max(tg[0], Math.Max(tg[2], tg[4]));
        double minY = Math.Min(tg[1], Math.Min(tg[3], tg[5])), maxY = Math.Max(tg[1], Math.Max(tg[3], tg[5]));
        CellRange(minX, minY, maxX, maxY, out int c0, out int r0, out int c1, out int r1);
        int tick = ++s.Tick;
        for (int r = r0; r <= r1; r++)
        {
            for (int c = c0; c <= c1; c++)
            {
                int cell = (r * _nx) + c;
                for (int k = _cellStart[cell]; k < _cellStart[cell + 1]; k++)
                {
                    int id = _cellItems[k];
                    if (s.Stamp[id] == tick)
                    {
                        continue;
                    }

                    s.Stamp[id] = tick;
                    if (_part[id] == part && _facet[id] == facet)
                    {
                        continue;
                    }

                    if (_depthMin[id] >= tDepthMax || Separated(tq, id))
                    {
                        continue;
                    }

                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>证明三角形 T 整片被挡（保守判定）：三顶点、重心与三条边中点共 7 条射线全部命中同一个遮挡三角形，且它在卡片平面的投影包含 T 的投影。</summary>
    public bool ProveHidden(ReadOnlySpan<double> t, Scratch s)
    {
        ArgumentNullException.ThrowIfNull(s);
        Span<double> tq = stackalloc double[6];
        for (int i = 0; i < 3; i++)
        {
            if (!_frame.Card(t[i * 3], t[(i * 3) + 1], t[(i * 3) + 2], out tq[i * 2], out tq[(i * 2) + 1]))
            {
                return false;
            }
        }

        Span<double> pts = stackalloc double[21];
        for (int i = 0; i < 9; i++)
        {
            pts[i] = t[i];
        }

        for (int a = 0; a < 3; a++)
        {
            pts[9 + a] = (t[a] + t[3 + a] + t[6 + a]) / 3;
            pts[12 + a] = (t[a] + t[3 + a]) / 2;
            pts[15 + a] = (t[3 + a] + t[6 + a]) / 2;
            pts[18 + a] = (t[6 + a] + t[a]) / 2;
        }

        List<int> common = s.Common;
        common.Clear();
        for (int p = 0; p < 7; p++)
        {
            Hits(pts[p * 3], pts[(p * 3) + 1], pts[(p * 3) + 2], s, firstOnly: false);
            if (p == 0)
            {
                common.AddRange(s.Hits);
            }
            else
            {
                common.RemoveAll(id => !s.Hits.Contains(id));
            }

            if (common.Count == 0)
            {
                return false;
            }
        }

        foreach (int id in common)
        {
            if (!_valid[id])
            {
                continue;
            }

            int b = id * 6;
            if (InTriangle(tq[0], tq[1], b) && InTriangle(tq[2], tq[3], b) && InTriangle(tq[4], tq[5], b))
            {
                return true;
            }
        }

        return false;
    }

    // 点在遮挡三角形的卡片平面投影内（含边界，两种绕向）。
    private bool InTriangle(double px, double py, int b)
    {
        double x1 = _card[b], y1 = _card[b + 1], x2 = _card[b + 2], y2 = _card[b + 3], x3 = _card[b + 4], y3 = _card[b + 5];
        double d1 = ((x2 - x1) * (py - y1)) - ((px - x1) * (y2 - y1));
        double d2 = ((x3 - x2) * (py - y2)) - ((px - x2) * (y3 - y2));
        double d3 = ((x1 - x3) * (py - y3)) - ((px - x3) * (y1 - y3));
        bool neg = d1 < 0 || d2 < 0 || d3 < 0;
        bool pos = d1 > 0 || d2 > 0 || d3 > 0;
        return !(neg && pos);
    }

    // 二维分离轴：两三角形六条边的法向上，投影区间的间隙 ≥ −τ（毫米）即分离。
    private bool Separated(ReadOnlySpan<double> tq, int id)
    {
        int b = id * 6;
        Span<double> o = stackalloc double[6];
        for (int i = 0; i < 6; i++)
        {
            o[i] = _card[b + i];
        }

        return SeparatedOnEdges(tq, tq, o) || SeparatedOnEdges(o, tq, o);
    }

    private static bool SeparatedOnEdges(ReadOnlySpan<double> edges, ReadOnlySpan<double> a, ReadOnlySpan<double> b)
    {
        for (int e = 0; e < 3; e++)
        {
            int n = e == 2 ? 0 : e + 1;
            double ex = edges[n * 2] - edges[e * 2], ey = edges[(n * 2) + 1] - edges[(e * 2) + 1];
            double len = Math.Sqrt((ex * ex) + (ey * ey));
            if (!(len > 0))
            {
                continue;
            }

            double nx = -ey / len, ny = ex / len;
            double aMin = double.PositiveInfinity, aMax = double.NegativeInfinity, bMin = double.PositiveInfinity, bMax = double.NegativeInfinity;
            for (int i = 0; i < 3; i++)
            {
                double pa = (a[i * 2] * nx) + (a[(i * 2) + 1] * ny);
                double pb = (b[i * 2] * nx) + (b[(i * 2) + 1] * ny);
                aMin = Math.Min(aMin, pa);
                aMax = Math.Max(aMax, pa);
                bMin = Math.Min(bMin, pb);
                bMax = Math.Max(bMax, pb);
            }

            if (bMin - aMax >= -Tau || aMin - bMax >= -Tau)
            {
                return true;
            }
        }

        return false;
    }
}
