using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Mesh.Boolean;
using SlicerNet.Core.Paint;
using SlicerNet.Core.Walls.Seams;

namespace SlicerNet.Core.Session;

internal static partial class DecalSolid
{
    // ---- 宿主与上下文 ----

    /// <summary>宿主：物体里的非派生模型零件（物体坐标 binary64，行列式 &lt; 0 的零件交换第 2、3 个下标）；焊合顶点在 <see cref="Weld"/> 的前 <see cref="VertexCount"/> 个。</summary>
    private sealed class Host
    {
        public int VertexCount;
        public int[] Faces = [];
        public int[] Part = [];
        public int[] Facet = [];
        public double[] Normal = [];   // 面积法线（叉积，未归一）
        public List<int>[] VertexFaces = [];

        public int FaceCount => Faces.Length / 3;
    }

    private sealed class Ctx
    {
        public DocumentDecal Decal = null!;
        public SolidParams P = null!;
        public Partition Part = null!;
        public Host Host = null!;
        public HostMemo? Memo;
        public Weld Weld = null!;
        public DecalOcclusion? Occlusion;
        public DecalOcclusion.Scratch? OccScratch;
        public DecalFrame? Frame;
        public DecalVec Dir;
        public DecalVec Eye;
        public bool Perspective;
        public bool Standalone;
        public double Eh;
        public bool HasCarve;
        public bool[] CarveCell = [];
        public WallQuery? Walls;

        /// <summary>局部路径的宿主索引；全扫描或独立贴花时 null。</summary>
        public LocalIndex? Local;

        public CancellationToken Cancel;

        public (double U, double V) Card(double x, double y, double z)
        {
            if (Frame is null)
            {
                return (x, y);
            }

            return Frame.Card(x, y, z, out double qx, out double qy) ? (qx, qy) : (double.NaN, double.NaN);
        }

        public bool Carved(int cell) => cell >= 0 && cell < CarveCell.Length && CarveCell[cell];

        /// <summary>n·r ≤ 0（r 为重心的映射射线，平行时 −d）：面朝向视线或与之平行。</summary>
        public bool TowardEye(Host h, int f)
        {
            double nx = h.Normal[3 * f], ny = h.Normal[(3 * f) + 1], nz = h.Normal[(3 * f) + 2];
            if (!Perspective)
            {
                return -((nx * Dir.X) + (ny * Dir.Y) + (nz * Dir.Z)) <= 0;
            }

            int a = h.Faces[3 * f], b = h.Faces[(3 * f) + 1], c = h.Faces[(3 * f) + 2];
            double rx = ((Weld.X(a) + Weld.X(b) + Weld.X(c)) / 3) - Eye.X, ry = ((Weld.Y(a) + Weld.Y(b) + Weld.Y(c)) / 3) - Eye.Y, rz = ((Weld.Z(a) + Weld.Z(b) + Weld.Z(c)) / 3) - Eye.Z;
            return (nx * rx) + (ny * ry) + (nz * rz) <= 0;
        }

        /// <summary>入选：n·d &gt; 0 且 n·r &lt; 0（r 为重心的映射射线，平行时 −d）。</summary>
        public bool Facing(Host h, int f)
        {
            double nx = h.Normal[3 * f], ny = h.Normal[(3 * f) + 1], nz = h.Normal[(3 * f) + 2];
            if (!((nx * Dir.X) + (ny * Dir.Y) + (nz * Dir.Z) > 0))
            {
                return false;
            }

            if (!Perspective)
            {
                return true;
            }

            int a = h.Faces[3 * f], b = h.Faces[(3 * f) + 1], c = h.Faces[(3 * f) + 2];
            double rx = ((Weld.X(a) + Weld.X(b) + Weld.X(c)) / 3) - Eye.X, ry = ((Weld.Y(a) + Weld.Y(b) + Weld.Y(c)) / 3) - Eye.Y, rz = ((Weld.Z(a) + Weld.Z(b) + Weld.Z(c)) / 3) - Eye.Z;
            return (nx * rx) + (ny * ry) + (nz * rz) < 0;
        }

        /// <summary>薄壁候选面：未被本贴花覆盖、单位法线 n·d ≤ 0.5 的宿主面。</summary>
        public TriangleSetAlias WallSet(bool[] covered)
        {
            var xyz = new List<double>();
            for (int f = 0; f < Host.FaceCount; f++)
            {
                if (covered[f])
                {
                    continue;
                }

                double nx = Host.Normal[3 * f], ny = Host.Normal[(3 * f) + 1], nz = Host.Normal[(3 * f) + 2];
                double len = Math.Sqrt((nx * nx) + (ny * ny) + (nz * nz));
                if (!(len > 0) || ((nx * Dir.X) + (ny * Dir.Y) + (nz * Dir.Z)) / len > 0.5)
                {
                    continue;
                }

                for (int k = 0; k < 3; k++)
                {
                    int v = Host.Faces[(3 * f) + k];
                    xyz.Add(Weld.X(v));
                    xyz.Add(Weld.Y(v));
                    xyz.Add(Weld.Z(v));
                }
            }

            return new TriangleSetAlias([.. xyz]);
        }
    }

    /// <summary><see cref="SeamPaint.TriangleSet"/>（Lix AABBTreeIndirect 半径查询）的本地名。</summary>
    private sealed class TriangleSetAlias(double[] xyz) : WallQuery
    {
        private readonly SeamPaint.TriangleSet _set = new(xyz);

        public override bool IsEmpty => _set.IsEmpty;

        public override bool AnyWithin(double x, double y, double z, double radius) => _set.AnyWithin(x, y, z, radius);
    }

    private static Ctx MakeContext(DocumentObject o, DocumentDecal d, SolidParams p, Partition pt, CancellationToken cancel)
    {
        var c = new Ctx { Decal = d, P = p, Part = pt, Standalone = d.Placement.Kind == DecalPlacementKind.Standalone, Cancel = cancel };
        double sI = DecalPainter.InstanceScale(o);
        c.Eh = p.Edge / sI;
        if (!(c.Eh >= 1e-3))
        {
            throw new DecalDeriveException(DecalPainter.ScaleMessage, d.Key);
        }

        c.CarveCell = new bool[d.Groups.Length + 1];
        for (int g = 0; g < d.Groups.Length; g++)
        {
            if (d.Groups[g].Effect is DecalGroups.Engrave or DecalGroups.Inlay)
            {
                c.CarveCell[g] = true;
                c.HasCarve = true;
            }
        }

        var host = new Host();
        if (c.Standalone)
        {
            c.Dir = new DecalVec(0, 0, 1);
            c.Weld = new Weld(c.Card);
            double x0 = pt.MinX - 1, y0 = pt.MinY - 1, x1 = pt.MaxX + 1, y1 = pt.MaxY + 1;
            int a = c.Weld.Id(x0, y0, 0, Src.OfVertex(0)), b = c.Weld.Id(x1, y0, 0, Src.OfVertex(1)), cc = c.Weld.Id(x1, y1, 0, Src.OfVertex(2)), dd = c.Weld.Id(x0, y1, 0, Src.OfVertex(3));
            host.VertexCount = 4;
            host.Faces = [a, b, cc, a, cc, dd];
            host.Part = [0, 0];
            host.Facet = [0, 1];
        }
        else
        {
            DecalProjection proj = d.Placement.Projection!;
            c.Frame = proj.ObjectToSvg();
            c.Dir = c.Frame.Dir;
            c.Eye = c.Frame.Eye;
            c.Perspective = c.Frame.Perspective;
            c.Weld = new Weld(c.Card);

            // 宿主焊合、面、法线与顶点 → 面取自宿主记忆（与贴花无关），卡片坐标按本贴花逐点重算。
            HostMemo memo = HostOf(o, cancel) ?? throw new DecalDeriveException(DecalPainter.NoHostMessage, d.Key);
            c.Memo = memo;
            if (FullScan)
            {
                c.Weld.Seed(memo);
            }
            else
            {
                // 局部路径：射线结构开头就要；焊合以宿主记忆为只读下层。
                c.Local = new LocalIndex(memo, memo.Bvh(cancel), memo.Untreed(cancel), cancel);
                c.Weld.Layer(memo);
            }

            Checkpoint("seed", cancel);
            host.VertexCount = memo.Source.Length;
            host.Faces = memo.Faces;
            host.Part = memo.Part;
            host.Facet = memo.Facet;
            host.Normal = memo.Normal;
            host.VertexFaces = memo.VertexFaces;
            List<(float[] Vertices, int[] Triangles, Affine34 Transform)> geometry = memo.Geometry;

            // 遮挡网格：登记范围为分区包围盒（外扩 1 mm）在图形坐标中的包围盒。
            double gx0 = double.PositiveInfinity, gy0 = double.PositiveInfinity, gx1 = double.NegativeInfinity, gy1 = double.NegativeInfinity;
            foreach ((double qx, double qy) in (ReadOnlySpan<(double, double)>)[(pt.MinX - 1, pt.MinY - 1), (pt.MaxX + 1, pt.MinY - 1), (pt.MaxX + 1, pt.MaxY + 1), (pt.MinX - 1, pt.MaxY + 1)])
            {
                (double gx, double gy) = CardToGraphic(d, qx, qy);
                gx0 = Math.Min(gx0, gx);
                gy0 = Math.Min(gy0, gy);
                gx1 = Math.Max(gx1, gx);
                gy1 = Math.Max(gy1, gy);
            }

            c.Occlusion = c.Local is null
                ? new DecalOcclusion(c.Frame, geometry, (gx0, gy0, gx1, gy1))
                : new DecalOcclusion(c.Frame, geometry, (gx0, gy0, gx1, gy1), c.Local.OcclusionFaces(c.Frame, (gx0, gy0, gx1, gy1)), cancel);
            OcclusionHook?.Invoke(c.Occlusion);
            Checkpoint("occlusion", cancel);
            c.OccScratch = c.Occlusion.NewScratch();
        }

        if (c.Standalone)
        {
            (host.Normal, host.VertexFaces) = Adjacency(host.Faces, host.VertexCount, c.Weld.XyzArray());
        }

        c.Host = host;
        return c;
    }

    /// <summary>面积法线（叉积，未归一）与顶点 → 面。</summary>
    private static (double[] Normal, List<int>[] VertexFaces) Adjacency(int[] faces, int vertexCount, double[] xyz)
    {
        int fc = faces.Length / 3;
        var normal = new double[fc * 3];
        var vertexFaces = new List<int>[vertexCount];
        for (int i = 0; i < vertexCount; i++)
        {
            vertexFaces[i] = [];
        }

        for (int f = 0; f < fc; f++)
        {
            int a = faces[3 * f], b = faces[(3 * f) + 1], cc = faces[(3 * f) + 2];
            var pa = new DecalVec(xyz[3 * a], xyz[(3 * a) + 1], xyz[(3 * a) + 2]);
            DecalVec n = (new DecalVec(xyz[3 * b], xyz[(3 * b) + 1], xyz[(3 * b) + 2]) - pa).Cross(new DecalVec(xyz[3 * cc], xyz[(3 * cc) + 1], xyz[(3 * cc) + 2]) - pa);
            normal[3 * f] = n.X;
            normal[(3 * f) + 1] = n.Y;
            normal[(3 * f) + 2] = n.Z;
            vertexFaces[a].Add(f);
            vertexFaces[b].Add(f);
            vertexFaces[cc].Add(f);
        }

        return (normal, vertexFaces);
    }

    // ---- 宿主记忆 ----

    /// <summary>
    /// 宿主记忆（只省时间）：物体全部宿主零件的焊合、面、面积法线、顶点 → 面、遮挡用的单精度几何与柱身净空的射线结构。只依赖宿主零件的网格与变换，与贴花无关。
    /// 按第一个宿主零件实例（引用）记忆，其余宿主零件以弱引用逐个核对：零件不可变，改动即换新实例而记忆不再命中；
    /// <see cref="ConditionalWeakTable{TKey, TValue}"/> 不延长零件生命周期、线程安全；记忆建好后只读，并发派生共用。
    /// </summary>
    private sealed class HostMemo
    {
        private readonly object _gate = new();
        private SeamVisibility.Bvh? _bvh;
        private int[]? _untreed;

        public required WeakReference<DocumentVolume>[] Others { get; init; }

        public required Dictionary<(long, long, long), int> Key { get; init; }

        public required double[] Xyz { get; init; }

        public required Src[] Source { get; init; }

        public required int[] Faces { get; init; }

        public required int[] Part { get; init; }

        public required int[] Facet { get; init; }

        public required double[] Normal { get; init; }

        public required List<int>[] VertexFaces { get; init; }

        public required List<(float[] Vertices, int[] Triangles, Affine34 Transform)> Geometry { get; init; }

        /// <summary>
        /// 焊合后三个编号有重复而被略去的原始三角形（零件, 原面），按（零件, 原面）升序：不在 <see cref="Faces"/> 里，
        /// 遮挡网格按原始三角形登记，局部路径无条件带上。
        /// </summary>
        public required (int Part, int Facet)[] Dropped { get; init; }

        /// <summary>遮挡网格的坐标（单精度原坐标经零件变换）与焊合坐标（双精度原坐标经变换再焊合）之差的上界（每分量，mm），取得比设计式宽。</summary>
        public required double Slack { get; init; }

        /// <summary>
        /// 宿主全部面的射线结构（首次用到时建；建到一半被取消时不记下，下次重建）。
        /// 另一个派生正在建时，等锁期间每 50 ms 查一次令牌（取消不必等别人的建树做完）。
        /// </summary>
        public SeamVisibility.Bvh Bvh(CancellationToken cancel)
        {
            bool taken = false;
            try
            {
                while (!Monitor.TryEnter(_gate, 50))
                {
                    cancel.ThrowIfCancellationRequested();
                }

                taken = true;
                cancel.ThrowIfCancellationRequested();
                if (_bvh is null)
                {
                    SeamVisibility.Bvh tree = SeamVisibility.Bvh.ForTriangles((double[])Xyz.Clone(), Faces, cancel);
                    var inTree = new bool[Faces.Length / 3];
                    for (int slot = 0; slot < tree.SlotCount; slot++)
                    {
                        if ((slot & 0xFFFF) == 0xFFFF)
                        {
                            cancel.ThrowIfCancellationRequested();
                        }

                        inTree[tree.SlotTriangle(slot)] = true;
                    }

                    var untreed = new List<int>();
                    for (int f = 0; f < inTree.Length; f++)
                    {
                        if ((f & 0xFFFF) == 0xFFFF)
                        {
                            cancel.ThrowIfCancellationRequested();
                        }

                        if (!inTree[f])
                        {
                            untreed.Add(f);
                        }
                    }

                    // 两样一起记下：取消时（上面或这个检查点抛出）都不记，下次重建。
                    Checkpoint("host-bvh", cancel);
                    _untreed = [.. untreed];
                    _bvh = tree;
                }

                return _bvh;
            }
            finally
            {
                if (taken)
                {
                    Monitor.Exit(_gate);
                }
            }
        }

        /// <summary>在 <see cref="Faces"/> 里、但射线结构没收的面（零面积、面积小到前缀和不变），升序；与射线结构同时建。局部查询无条件并入候选。</summary>
        public int[] Untreed(CancellationToken cancel)
        {
            _ = Bvh(cancel);
            return _untreed!;
        }

        /// <summary>其余宿主零件仍是同一批实例、同一次序。</summary>
        public bool Matches(List<DocumentVolume> hosts)
        {
            if (Others.Length != hosts.Count - 1)
            {
                return false;
            }

            for (int i = 0; i < Others.Length; i++)
            {
                if (!Others[i].TryGetTarget(out DocumentVolume? v) || !ReferenceEquals(v, hosts[i + 1]))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private static readonly ConditionalWeakTable<DocumentVolume, HostMemo> HostMemos = new();

    /// <summary>物体的宿主记忆；没有宿主零件时 null。</summary>
    private static HostMemo? HostOf(DocumentObject o, CancellationToken cancel)
    {
        var hosts = new List<DocumentVolume>();
        foreach (DocumentVolume v in o.Volumes)
        {
            if (DecalPainter.IsHost(v))
            {
                hosts.Add(v);
            }
        }

        if (hosts.Count == 0)
        {
            return null;
        }

        if (HostMemos.TryGetValue(hosts[0], out HostMemo? memo) && memo.Matches(hosts))
        {
            return memo;
        }

        memo = BuildHost(hosts, cancel);
        HostMemos.AddOrUpdate(hosts[0], memo);
        return memo;
    }

    /// <summary>宿主零件按位置焊合（物体坐标 binary64，行列式 &lt; 0 的零件交换第 2、3 个下标，退化面略去），并算面积法线与顶点 → 面。</summary>
    private static HostMemo BuildHost(List<DocumentVolume> hosts, CancellationToken cancel)
    {
        var weld = new Weld(static (_, _, _) => (0, 0));
        var geometry = new List<(float[] Vertices, int[] Triangles, Affine34 Transform)>();
        var faces = new List<int>();
        var parts = new List<int>();
        var facets = new List<int>();
        var dropped = new List<(int Part, int Facet)>();
        double slack = 0, magnitude = 0;
        foreach (DocumentVolume v in hosts)
        {
            Checkpoint("host", cancel);
            int part = geometry.Count;
            double[] cm = v.Mesh.CoordinatesMm;
            var fv = new float[cm.Length];
            double reach = 0; // max|原坐标|，并在原有的单精度化循环里，不另扫一遍
            for (int i = 0; i < cm.Length; i++)
            {
                fv[i] = (float)cm[i];
                reach = Math.Max(reach, Math.Abs(cm[i]));
            }

            geometry.Add((fv, v.Mesh.Triangles, v.Transform));
            Affine34 t = v.Transform;

            // 单精度化的误差经零件变换放大：‖A‖∞ · 2⁻²⁴ · max|原坐标|。
            double norm = Math.Max(Math.Abs(t.A00) + Math.Abs(t.A01) + Math.Abs(t.A02), Math.Max(Math.Abs(t.A10) + Math.Abs(t.A11) + Math.Abs(t.A12), Math.Abs(t.A20) + Math.Abs(t.A21) + Math.Abs(t.A22)));
            slack = Math.Max(slack, norm * Math.ScaleB(1.0, -24) * reach);
            double det = (t.A00 * ((t.A11 * t.A22) - (t.A12 * t.A21))) - (t.A01 * ((t.A10 * t.A22) - (t.A12 * t.A20))) + (t.A02 * ((t.A10 * t.A21) - (t.A11 * t.A20)));
            var ids = new int[cm.Length / 3];
            for (int i = 0; i < ids.Length; i++)
            {
                if ((i & 0xFFFF) == 0xFFFF)
                {
                    Checkpoint("host-weld", cancel);
                }

                (double x, double y, double z) = t.Apply(cm[3 * i], cm[(3 * i) + 1], cm[(3 * i) + 2]);
                magnitude = Math.Max(magnitude, Math.Max(Math.Abs(x), Math.Max(Math.Abs(y), Math.Abs(z)))); // 不小于焊合坐标的最大绝对值
                ids[i] = weld.Id(x, y, z, Src.OfVertex(weld.Count));
            }

            int[] tri = v.Mesh.Triangles;
            for (int f = 0; f < tri.Length / 3; f++)
            {
                int a = ids[tri[3 * f]], b = ids[tri[(3 * f) + 1]], cc = ids[tri[(3 * f) + 2]];
                if (a == b || b == cc || cc == a)
                {
                    dropped.Add((part, f));
                    continue;
                }

                faces.Add(a);
                faces.Add(det < 0 ? cc : b);
                faces.Add(det < 0 ? b : cc);
                parts.Add(part);
                facets.Add(f);
            }
        }

        double[] xyz = weld.XyzArray();
        int[] faceArray = [.. faces];
        Checkpoint("host-weld", cancel);
        (double[] normal, List<int>[] vertexFaces) = Adjacency(faceArray, weld.Count, xyz);
        Checkpoint("host-adjacency", cancel);
        var others = new WeakReference<DocumentVolume>[hosts.Count - 1];
        for (int i = 1; i < hosts.Count; i++)
        {
            others[i - 1] = new WeakReference<DocumentVolume>(hosts[i]);
        }

        return new HostMemo
        {
            Others = others,
            Key = weld.KeyMap,
            Xyz = xyz,
            Source = weld.SourceArray(),
            Faces = faceArray,
            Part = [.. parts],
            Facet = [.. facets],
            Normal = normal,
            VertexFaces = vertexFaces,
            Geometry = geometry,
            Dropped = [.. dropped],

            // 设计式 max_k(‖A_k‖∞·2⁻²⁴·L_k) + 2e-7 + 4 ulp(M)，这里取 2 倍加 1e-6 + 1e-9·M：只会多收候选面。
            Slack = (2 * slack) + 1e-6 + (1e-9 * magnitude),
        };
    }

    // ---------------------------------------------------------------- 派生

    /// <summary>零件（Seq 编码）：类型、格集合、凸起类 / 刻入类、所属组（刻槽为 −1）。</summary>
    private sealed record PartSpec(int Seq, DocumentVolumeType Type, bool Raise, bool Plate, int Group, int OutlineKey, HashSet<int> Cells, string Name, int Filament);

    public static Result Derive(DocumentObject o, DocumentDecal d) => Derive(o, d, CancellationToken.None);

    /// <summary>同上，可取消：各阶段边界、覆盖网格细分每 4096 个三角形、叶裁切每 4096 叶、每个零件处检查，取消抛 <see cref="OperationCanceledException"/>。不取消时与原签名逐字节相同。</summary>
    public static Result Derive(DocumentObject o, DocumentDecal d, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(d);
        Checkpoint("start", cancel);
        if (Check(d, out SolidParams? checkedParams) is { } error)
        {
            throw new DecalDeriveException(error.TrimEnd('.'), d.Key);
        }

        SolidParams p = checkedParams!;
        Plan2D plan = Prepare(d, p);
        Checkpoint("prepare2d", cancel);
        Partition pt = BuildPartition(d, plan);
        Checkpoint("partition", cancel);
        var warnings = new SortedDictionary<string, int>(StringComparer.Ordinal);
        if (pt.Seg.Length == 0)
        {
            return new Result([], warnings, 0, 0);
        }

        Ctx c = MakeContext(o, d, p, pt, cancel);
        Checkpoint("context", cancel);
        Cover cover = BuildCover(c);
        Checkpoint("cover", cancel);

        // 零件表（按 Seq 升序）。
        string baseName = d.Source.Kind == DecalSourceKind.Text && d.Source.Content.Length > 0 ? d.Source.Content : "Decal";
        var specs = new List<PartSpec>();
        var engraveCells = new HashSet<int>();
        int plateGroup = -1;
        for (int g = 0; g < d.Groups.Length; g++)
        {
            int key = DecalGroups.KeyOf(d, g);
            DecalGroup group = d.Groups[g];
            switch (group.Effect)
            {
                case DecalGroups.Raise when plan.Groups[g] is not null:
                    specs.Add(new PartSpec(key, DocumentVolumeType.ModelPart, true, false, g, g, [g], baseName, group.Filament));
                    break;
                case DecalGroups.Inlay when plan.Groups[g] is not null:
                    specs.Add(new PartSpec(key, DocumentVolumeType.ModelPart, true, false, g, g, [g], baseName, group.Filament));
                    specs.Add(new PartSpec(InlaySeqBase + key, DocumentVolumeType.ParameterModifier, false, false, g, g, [g], baseName + " inlay", group.Filament));
                    break;
                case DecalGroups.Engrave when plan.Groups[g] is not null:
                    engraveCells.Add(g);
                    break;
                case DecalGroups.Plate:
                    plateGroup = g;
                    break;
            }
        }

        if (engraveCells.Count > 0)
        {
            specs.Add(new PartSpec(EngraveSeq, DocumentVolumeType.NegativeVolume, false, false, -1, EngraveKey, engraveCells, baseName + " engrave", 0));
        }

        if (plateGroup >= 0 && plan.Plate is not null)
        {
            var cells = new HashSet<int> { d.Groups.Length };
            for (int g = 0; g < d.Groups.Length; g++)
            {
                if (d.Groups[g].Effect == DecalGroups.Raise)
                {
                    cells.Add(g);
                }
            }

            specs.Add(new PartSpec(PlateSeq + DecalGroups.KeyOf(d, plateGroup), DocumentVolumeType.ModelPart, true, true, plateGroup, -1, cells, baseName + " plate", d.Groups[plateGroup].Filament));
        }

        Collections.StableSort.Sort(specs, Comparer<PartSpec>.Create((a, b) => a.Seq.CompareTo(b.Seq)));

        Weld w = c.Weld;
        int nv = w.Count;
        var k = new double[nv];
        var steep = new bool[nv];
        var known = new bool[nv];
        double Kof(int v)
        {
            if (!known[v])
            {
                known[v] = true;
                DecalVec n = PointNormal(c, w.SourceOf(v), cover.Selected);
                double cos = n.Dot(c.Dir);
                if (cos >= 1 / KMax)
                {
                    k[v] = 1 / cos;
                }
                else
                {
                    k[v] = KMax;
                    steep[v] = true;
                }
            }

            return k[v];
        }

        // 平顶：σ 的范围（全部凸起类零件的覆盖顶点）。
        double sigmaMax = double.NegativeInfinity, sigmaMin = double.PositiveInfinity, plateSigmaMax = double.NegativeInfinity;
        for (int t = 0; t < cover.Cell.Count; t++)
        {
            int cell = cover.Cell[t];
            bool raiseCell = cell == d.Groups.Length || (cell >= 0 && d.Groups[cell].Effect is DecalGroups.Raise or DecalGroups.Inlay);
            if (!raiseCell)
            {
                continue;
            }

            for (int j = 0; j < 3; j++)
            {
                int v = cover.Tri[(3 * t) + j];
                double s = Sigma(c, w, v);
                sigmaMax = Math.Max(sigmaMax, s);
                sigmaMin = Math.Min(sigmaMin, s);
                if (plateGroup >= 0 && (cell == d.Groups.Length || d.Groups[cell].Effect == DecalGroups.Raise))
                {
                    plateSigmaMax = Math.Max(plateSigmaMax, s);
                }
            }
        }

        if (p.Flat && double.IsFinite(sigmaMax) && (sigmaMax - sigmaMin) + p.Height > p.MaxLift)
        {
            throw new DecalDeriveException(FlatLiftMessage, d.Key);
        }

        double zPlate = plateSigmaMax + p.PlateHeight;
        double zTop = (plateGroup >= 0 ? zPlate : sigmaMax) + p.Height;

        Checkpoint("bvh-start", cancel);
        SeamVisibility.Bvh? bvh = null;
        if (!c.Standalone)
        {
            bvh = c.Memo!.Bvh(cancel);
        }

        Checkpoint("bvh", cancel);

        var scratch = new List<int>();
        var parts = new List<DerivedVolume>();
        int thinWall = 0, thinDetail = 0, column = 0, selfCheck = 0;
        var steepSeen = new HashSet<int>();
        bool horizontal = Horizontal(o, c.Dir);
        long covered = 0;
        for (int t = 0; t < cover.Cell.Count; t++)
        {
            covered += cover.Cell[t] >= 0 ? 1 : 0;
        }

        var built = new List<(PartSpec Spec, double[] Xyz, int[] Tri, int Skin, int[] Owner)>();
        foreach (PartSpec spec in specs)
        {
            Checkpoint("part", cancel);
            var tris = new List<int>();
            for (int t = 0; t < cover.Cell.Count; t++)
            {
                if (spec.Cells.Contains(cover.Cell[t]))
                {
                    tris.Add(t);
                }
            }

            if (tris.Count == 0)
            {
                continue;
            }

            SegGrid? outline = spec.OutlineKey == -1 ? null : pt.PartOutline.GetValueOrDefault(spec.OutlineKey);
            var mesh = new PartMesh(c, cover, tris);
            double Delta(int lv, double bound)
            {
                if (outline is null)
                {
                    return double.PositiveInfinity;
                }

                return outline.Distance(mesh.U[lv], mesh.V[lv], bound, scratch);
            }

            double E(int lv) => p.Straight ? 1 : p.E(Math.Min(Delta(lv, p.Width), p.Width));

            void Heights(int lv)
            {
                int gid = mesh.Global[lv];
                double kk = gid >= 0 ? Kof(gid) : PointK(c, mesh.Source[lv], cover.Selected);
                if (gid >= 0 && steep[gid])
                {
                    steepSeen.Add(gid);
                }

                var s = new DecalVec(mesh.X[lv], mesh.Y[lv], mesh.Z[lv]);
                double sigma = s.Dot(c.Dir);
                bool onPlate = plateGroup >= 0 && spec.Raise && !spec.Plate;
                double sinkPlain = c.Standalone ? 0 : Sink;
                if (spec.Plate)
                {
                    DecalVec b = p.Flat ? s + (c.Dir * (zPlate - sigma)) : s + (c.Dir * (p.PlateHeight * kk));
                    mesh.Top[lv] = b;
                    mesh.Bottom[lv] = s - (c.Dir * sinkPlain);
                }
                else if (spec.Raise)
                {
                    DecalVec b0 = !onPlate ? s : p.Flat ? s + (c.Dir * (zPlate - sigma)) : s + (c.Dir * (p.PlateHeight * kk));
                    double e = E(lv);
                    mesh.Bottom[lv] = b0 - (c.Dir * (onPlate ? Sink : sinkPlain));
                    mesh.Top[lv] = p.Flat ? s + (c.Dir * (zTop - (p.Drop * (1 - e)) - sigma)) : b0 + (c.Dir * (p.Height * e * kk));
                }
                else
                {
                    double target = p.Depth * E(lv) * kk;
                    double depth = c.Walls is null ? target : WallDepth(c.Walls, s, c.Dir, target, p.MinWall, out bool clamped, ref thinWall);
                    mesh.Top[lv] = s + (c.Dir * Lift);
                    mesh.Bottom[lv] = s - (c.Dir * depth);
                }
            }

            for (int lv = 0; lv < mesh.Count; lv++)
            {
                Heights(lv);
            }

            // 限深后底面再加密：底面边 > 0.1 mm 的按中点细分，新点照样步进限深；至多 8 轮。
            // 只加密薄壁区里的边（边的表面中点离候选面 < t·k_max + minWall + 边长）：对全部底面边加密时，
            // 远离候选面的整片平台也被细分到 0.1 mm 以下（50 万面宿主上 80 × 20 mm 刻槽超过 200 万三角形），而那里的误差界本来就成立。
            if (!spec.Raise && c.Walls is not null && !c.Walls.IsEmpty)
            {
                WallQuery walls = c.Walls;
                bool InZone(int a, int b)
                {
                    double len = Math.Sqrt(((mesh.X[a] - mesh.X[b]) * (mesh.X[a] - mesh.X[b])) + ((mesh.Y[a] - mesh.Y[b]) * (mesh.Y[a] - mesh.Y[b])) + ((mesh.Z[a] - mesh.Z[b]) * (mesh.Z[a] - mesh.Z[b])));
                    return walls.AnyWithin((mesh.X[a] + mesh.X[b]) / 2, (mesh.Y[a] + mesh.Y[b]) / 2, (mesh.Z[a] + mesh.Z[b]) / 2, (p.Depth * KMax) + p.MinWall + len);
                }

                int round = 0;
                while (mesh.SplitLongBottom(0.1, Heights, InZone))
                {
                    if (++round > 8)
                    {
                        throw new DecalDeriveException(DecalPainter.BudgetMessage, d.Key);
                    }
                }
            }

            if (!spec.Plate && outline is not null && p.MinWall > 0)
            {
                foreach (List<int> island in mesh.Islands())
                {
                    bool thin = true;
                    foreach (int lv in island)
                    {
                        if (double.IsPositiveInfinity(Delta(lv, p.MinWall / 2)))
                        {
                            thin = false;
                            break;
                        }
                    }

                    thinDetail += thin ? 1 : 0;
                }
            }

            Checkpoint("heights", cancel);
            if (bvh is not null)
            {
                for (int lv = 0; lv < mesh.Count; lv++)
                {
                    if ((lv & 0xFFF) == 0xFFF)
                    {
                        Checkpoint("column", cancel);
                    }

                    var s = new DecalVec(mesh.X[lv], mesh.Y[lv], mesh.Z[lv]);
                    double len = (mesh.Top[lv] - s).Dot(c.Dir);
                    DecalVec o0 = s + (c.Dir * 1e-4);
                    if (len > 1e-4 && bvh.FirstHitDistance(o0.X, o0.Y, o0.Z, c.Dir.X, c.Dir.Y, c.Dir.Z, out double hit, out _, out _, out _) && hit < len - 1e-4)
                    {
                        column++;
                    }
                }
            }

            mesh.SplitPinches();
            Checkpoint("pinches", cancel);
            (double[] xyz, int[] tri, int[] owner) = mesh.Solid();

            int skin = c.Perspective && ((spec.Raise && p.Flat) || !spec.Raise) ? mesh.Count : 0;
            built.Add((spec, xyz, tri, skin, owner));
        }

        // 归一化、检查、零件。
        bool single = c.Standalone && built.Count == 1;
        int limit = TriangleLimitOverride ?? 2_000_000;
        foreach ((PartSpec spec, double[] xyz, int[] tri, int skin, int[] owner) in built)
        {
            Checkpoint("normalize", cancel);
            foreach (double x in xyz)
            {
                if (!double.IsFinite(x))
                {
                    throw new DecalDeriveException(InvalidMessage, d.Key);
                }
            }

            (double[] fxyz, int[] ftri) = Collapse(xyz, tri, out int[] root, out int[] origin, cancel);
            if (ftri.Length / 3 > limit)
            {
                throw new DecalDeriveException(TooManyMessage, d.Key);
            }

            if (ftri.Length == 0)
            {
                continue;
            }

            Checkpoint("collapse", cancel);
            (DocumentMesh m, double sx, double sy, double sz) = DocumentImport.NormalizeToFixedPoint(fxyz, ftri);
            Checkpoint("normalized", cancel);

            // 透视折叠：在写出的这份单精度网格上，平顶的顶皮（顶点 0..skin−1）、刻入类的底皮（skin..2·skin−1）沿 d 的投影有翻转三角形。
            // 皮面按 Collapse 后的下标认（三个顶点都在皮的范围内；合并到别处的不算）；归一化保持三角形次序，坐标取归一化后的值。
            if (skin > 0)
            {
                int lo = spec.Raise ? 0 : skin, hi = lo + skin;
                // 皮的顶点：合并后的顶点只要并入了该皮的任一原顶点就算（单精度化可能把别的顶点并进来，按下标范围认会漏面）。
                var inSkin = new bool[root.Length];
                for (int i = lo; i < hi; i++)
                {
                    inSkin[root[i]] = true;
                }

                double sign = spec.Raise ? 1 : -1; // 底皮按反绕向写出，其外法线背向 d
                double[] q = m.CoordinatesMm;
                int[] mt = m.Triangles;
                for (int t = 0; t < ftri.Length; t += 3)
                {
                    if (!inSkin[ftri[t]] || !inSkin[ftri[t + 1]] || !inSkin[ftri[t + 2]])
                    {
                        continue;
                    }

                    DecalVec pa = Vec(q, mt[t]), pb = Vec(q, mt[t + 1]), pc = Vec(q, mt[t + 2]);
                    if (!(sign * (pb - pa).Cross(pc - pa).Dot(c.Dir) > 0))
                    {
                        throw new DecalDeriveException(FoldMessage, d.Key);
                    }
                }
            }
            Checkpoint("selfcheck", cancel);
            int bad = 0;
            if (StrictChecks || SelfChecks)
            {
                var layers = new CoverLayers(xyz, tri, owner, origin, c.Dir);
                bad = SelfCheck(m, layers.Excused);
            }

            if (bad > 0)
            {
                if (StrictChecks)
                {
                    throw new DecalDeriveException("Decal part failed its self-check (" + spec.Name + ")", d.Key);
                }

                DecalDerivation.DebugLog?.Invoke("Decal '" + d.Key.ToString("D") + "' part " + spec.Seq.ToString(CultureInfo.InvariantCulture) + " failed its self-check.");
                selfCheck += bad;
            }

            ImmutableSortedDictionary<string, string> config = DecalGuards.EmptyMap;
            if (spec.Type != DocumentVolumeType.NegativeVolume)
            {
                config = config.Add("extruder", spec.Filament.ToString(CultureInfo.InvariantCulture));
            }

            if (spec.Raise && p.Flat && horizontal)
            {
                config = config.Add("ironing_type", "top");
            }

            Affine34 transform = single ? Affine34.Identity : Affine34.Identity with { A03 = sx, A13 = sy, A23 = sz };
            parts.Add(new DerivedVolume(spec.Name, spec.Type, m, transform, spec.Seq, config));
        }

        double regionArea = 0;
        for (int g = 0; g < d.Groups.Length; g++)
        {
            if (plan.Groups[g] is { } set && DecalGroups.IsVolume(d.Groups[g].Effect) && !(plan.Plate is not null && d.Groups[g].Effect == DecalGroups.Raise))
            {
                regionArea += (double)set.Area2() / 2 * Unit * Unit;
            }
        }

        if (plan.Plate is { } plateSet)
        {
            regionArea += (double)plateSet.Area2() / 2 * Unit * Unit;
        }

        double coveredArea = 0;
        for (int t = 0; t < cover.Cell.Count; t++)
        {
            if (cover.Cell[t] >= 0)
            {
                int a = cover.Tri[3 * t], b = cover.Tri[(3 * t) + 1], cc = cover.Tri[(3 * t) + 2];
                coveredArea += Math.Abs(Cross2(w.U(a), w.V(a), w.U(b), w.V(b), w.U(cc), w.V(cc))) / 2;
            }
        }

        double deficit = Math.Max(0, regionArea - coveredArea);
        double percent = regionArea > 0 ? Math.Min(100, 100 * deficit / regionArea) : 0;
        if (cover.Backfacing > 0)
        {
            warnings["clipped-backfacing"] = cover.Backfacing;
        }
        else if (deficit > (1e-6 * regionArea) + 1e-4)
        {
            warnings["clipped-outside"] = Math.Max(1, (int)Math.Ceiling(percent));
        }

        Add(warnings, "steep", steepSeen.Count);
        Add(warnings, "thin-wall", thinWall);
        Add(warnings, "thin-detail", thinDetail);
        Add(warnings, "column-hits-model", column);
        Add(warnings, SelfCheckCode, selfCheck);
        return new Result(parts, warnings, covered, percent);
    }


    private static void Add(SortedDictionary<string, int> w, string code, int count)
    {
        if (count > 0)
        {
            w[code] = count;
        }
    }

    private static DecalVec Vec(double[] xyz, int i) => new(xyz[3 * i], xyz[(3 * i) + 1], xyz[(3 * i) + 2]);

    private static double Sigma(Ctx c, Weld w, int v) => new DecalVec(w.X(v), w.Y(v), w.Z(v)).Dot(c.Dir);

    internal static bool TopHorizontal(DocumentObject o, DocumentDecal d) =>
        Horizontal(o, d.Placement.Projection is { } p ? p.Dir.Normalized() : new DecalVec(0, 0, 1));

    private static bool Horizontal(DocumentObject o, DecalVec d)
    {
        double cos1 = Math.Cos(Math.PI / 180);
        if (o.Instances.IsDefaultOrEmpty)
        {
            return d.Normalized().Z >= cos1;
        }

        foreach (DocumentInstance i in o.Instances)
        {
            Affine34 t = i.Transform;
            var v = new DecalVec((t.A00 * d.X) + (t.A01 * d.Y) + (t.A02 * d.Z), (t.A10 * d.X) + (t.A11 * d.Y) + (t.A12 * d.Z), (t.A20 * d.X) + (t.A21 * d.Y) + (t.A22 * d.Z));
            if (!(v.Normalized().Z >= cos1))
            {
                return false;
            }
        }

        return true;
    }

    private static DecalVec PointNormal(Ctx c, Src s, bool[] selected)
    {
        Host h = c.Host;
        double x = 0, y = 0, z = 0;
        void AddFace(int f)
        {
            x += h.Normal[3 * f];
            y += h.Normal[(3 * f) + 1];
            z += h.Normal[(3 * f) + 2];
        }

        if (s.Kind == Src.Face)
        {
            AddFace(s.A);
        }
        else if (s.Kind == Src.Vertex)
        {
            foreach (int f in h.VertexFaces[s.A])
            {
                if (selected[f])
                {
                    AddFace(f);
                }
            }
        }
        else
        {
            foreach (int f in h.VertexFaces[s.A])
            {
                if (selected[f] && (h.Faces[3 * f] == s.B || h.Faces[(3 * f) + 1] == s.B || h.Faces[(3 * f) + 2] == s.B))
                {
                    AddFace(f);
                }
            }
        }

        return new DecalVec(x, y, z).Normalized();
    }

    private static double PointK(Ctx c, Src s, bool[] selected)
    {
        double cos = PointNormal(c, s, selected).Dot(c.Dir);
        return cos >= 1 / KMax ? 1 / cos : KMax;
    }

    /// <summary>
    /// 薄壁限深：从 s 沿刻入方向按 0.05 mm 步进整段刻入线段（末步取到终点），每个样点查半径 minWall；第一个不合格的样点与前一点之间二分 16 次求最深的合格点。
    /// s 本身不合格取 0。被限深计一次 thin-wall。
    /// </summary>
    private static double WallDepth(WallQuery walls, DecalVec s, DecalVec d, double target, double minWall, out bool clamped, ref int count)
    {
        clamped = false;
        if (walls.IsEmpty || !(target > 0))
        {
            return Math.Max(0, target);
        }

        bool Bad(double depth)
        {
            DecalVec q = s - (d * depth);
            return walls.AnyWithin(q.X, q.Y, q.Z, minWall);
        }

        if (Bad(0))
        {
            clamped = true;
            count++;
            return 0;
        }

        const double step = 0.05;
        double prev = 0;
        for (int i = 1; ; i++)
        {
            double at = Math.Min(i * step, target);
            if (Bad(at))
            {
                double lo = prev, hi = at;
                for (int it = 0; it < 16; it++)
                {
                    double mid = (lo + hi) / 2;
                    if (Bad(mid))
                    {
                        hi = mid;
                    }
                    else
                    {
                        lo = mid;
                    }
                }

                clamped = true;
                count++;
                return lo;
            }

            if (at >= target)
            {
                return target;
            }

            prev = at;
        }
    }

    // ---- 检查 ----

    /// <summary>单精度化后长度 &lt; 1e-5 mm 的边两端合并（保留序号小者）、再合并因此翻面或退化的面，并删去退化面。</summary>
    internal static (double[] Xyz, int[] Tri) Collapse(double[] xyz, int[] tri) => Collapse(xyz, tri, out _, CancellationToken.None);

    /// <summary>同上；<paramref name="root"/>[i] 为原顶点 i 最终并入的顶点（输出三角形里用的下标）。修复遍每 4096 个面、每次找相邻面后查取消。</summary>
    internal static (double[] Xyz, int[] Tri) Collapse(double[] xyz, int[] tri, out int[] root, CancellationToken cancel) => Collapse(xyz, tri, out root, out _, cancel);

    /// <summary>同上；<paramref name="origin"/>[k] 为输出第 k 个面来自的输入面（帽形修复劈出的两面都记被劈的相邻面），自检按它找面所属的覆盖三角形。</summary>
    internal static (double[] Xyz, int[] Tri) Collapse(double[] xyz, int[] tri, out int[] root, out int[] origin, CancellationToken cancel)
    {
        int n = xyz.Length / 3;
        var f = new double[xyz.Length];
        for (int i = 0; i < f.Length; i++)
        {
            f[i] = (float)xyz[i];
        }

        var parent = new int[n];
        for (int i = 0; i < n; i++)
        {
            parent[i] = i;
        }

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        for (int t = 0; t < tri.Length; t += 3)
        {
            for (int j = 0; j < 3; j++)
            {
                int a = tri[t + j], b = tri[t + ((j + 1) % 3)];
                double dx = f[3 * a] - f[3 * b], dy = f[(3 * a) + 1] - f[(3 * b) + 1], dz = f[(3 * a) + 2] - f[(3 * b) + 2];
                if ((dx * dx) + (dy * dy) + (dz * dz) < 1e-10)
                {
                    int ra = Find(a), rb = Find(b);
                    if (ra != rb)
                    {
                        parent[Math.Max(ra, rb)] = Math.Min(ra, rb);
                    }
                }
            }
        }

        // 单精度化与上面的合并会移动顶点（舍入至多半个单精度单位，合并至多 1e-5 mm）：比这更薄的狭长面可能因此翻面或压成共线，在皮上形成折叠、与侧壁相交。
        // 这样的面（单精度法线与 binary64 原面法线反向，或单精度下退化）按对着最长边的顶点（apex）处理，顶点不做长距离移动：
        // · apex 离最长边某端 ≤ 1e-5 mm（针形）→ 并到该端；
        // · 否则（帽形）→ 把隔着最长边的相邻面 (e1, e0, x) 在 apex 处劈成 (e1, apex, x)、(apex, e0, x)，删去该面，网格仍闭合。找不到相邻面（非流形输入）时不动，交自检判。
        // 每遍按面序号，确定；遍数封顶（只防病态输入）。
        var faces = new List<int>(tri);
        var source = new List<int>(tri.Length / 3);
        for (int t = 0; t < tri.Length / 3; t++)
        {
            source.Add(t);
        }

        for (int pass = 0, budget = 64; pass < budget; pass++)
        {
            bool again = false;
            for (int t = 0; t < faces.Count; t += 3)
            {
                if ((t % (3 * 4096)) == 0)
                {
                    Checkpoint("collapse-pass", cancel);
                }

                if (faces[t] < 0)
                {
                    continue;
                }

                int a = Find(faces[t]), b = Find(faces[t + 1]), c = Find(faces[t + 2]);
                if (a == b || b == c || c == a || !Inverted(xyz, faces[t], faces[t + 1], faces[t + 2], f, a, b, c))
                {
                    continue;
                }

                double ab = Len2(f, a, b), bc = Len2(f, b, c), ca = Len2(f, c, a);
                (int apex, int e0, int e1) = ab >= bc && ab >= ca ? (c, a, b) : bc >= ca ? (a, b, c) : (b, c, a); // 面内有向边 e0 → e1
                double d0 = Len2(f, apex, e0), d1 = Len2(f, apex, e1);
                if (Math.Min(d0, d1) <= 1e-10)
                {
                    parent[apex] = d0 <= d1 ? e0 : e1;
                    again = true;
                    continue;
                }

                int nb = Neighbour(faces, t, e1, e0, Find);
                cancel.ThrowIfCancellationRequested();
                if (nb < 0)
                {
                    continue;
                }

                int x = Find(faces[nb]) != e1 && Find(faces[nb]) != e0 ? faces[nb] : Find(faces[nb + 1]) != e1 && Find(faces[nb + 1]) != e0 ? faces[nb + 1] : faces[nb + 2];
                (faces[nb], faces[nb + 1], faces[nb + 2]) = (e1, apex, x);
                faces.AddRange([apex, e0, x]);
                source.Add(source[nb / 3]);
                faces[t] = faces[t + 1] = faces[t + 2] = -1;
                again = true;
            }

            if (!again)
            {
                break;
            }
        }

        // 含有向边 from → to 的另一面（不是 skip）；没有为 −1。只在帽形修复时调用（极少），线性扫描。
        static int Neighbour(List<int> faces, int skip, int from, int to, Func<int, int> find)
        {
            for (int k = 0; k < faces.Count; k += 3)
            {
                if (k == skip || faces[k] < 0)
                {
                    continue;
                }

                for (int j = 0; j < 3; j++)
                {
                    if (find(faces[k + j]) == from && find(faces[k + ((j + 1) % 3)]) == to)
                    {
                        return k;
                    }
                }
            }

            return -1;
        }

        // 合并可把比单精度更薄的一片实体压成两张重合、方向相反的面（零厚度）：这样的一对面互相抵消，一起删去——每条相关边少两个面，
        // 其余部分仍闭合；整块都薄于单精度时零件为空，调用方跳过。同向的重复面不动（那是真缺陷，交自检判）。
        var kept = new List<(int A, int B, int C)>(tri.Length / 3);
        var keptSource = new List<int>(tri.Length / 3);
        var open = new Dictionary<(int, int, int), List<(int Index, bool Even)>>();
        for (int t = 0; t < faces.Count; t += 3)
        {
            if (faces[t] < 0)
            {
                continue;
            }

            int a = Find(faces[t]), b = Find(faces[t + 1]), c = Find(faces[t + 2]);
            if (a == b || b == c || c == a)
            {
                continue;
            }

            (int, int, int) key = Canonical(a, b, c, out bool even);
            if (!open.TryGetValue(key, out List<(int Index, bool Even)>? same))
            {
                open[key] = same = [];
            }

            int twin = same.FindIndex(e => e.Even != even);
            if (twin >= 0)
            {
                kept[same[twin].Index] = (-1, -1, -1);
                same.RemoveAt(twin);
                continue;
            }

            same.Add((kept.Count, even));
            kept.Add((a, b, c));
            keptSource.Add(source[t / 3]);
        }

        var outTri = new List<int>(kept.Count * 3);
        var outSource = new List<int>(kept.Count);
        for (int k = 0; k < kept.Count; k++)
        {
            (int a, int b, int c) = kept[k];
            if (a >= 0)
            {
                outTri.Add(a);
                outTri.Add(b);
                outTri.Add(c);
                outSource.Add(keptSource[k]);
            }
        }

        origin = [.. outSource];

        root = new int[n];
        for (int i = 0; i < n; i++)
        {
            root[i] = Find(i);
        }

        return (f, [.. outTri]);

        // 顶点集合的规范键（升序）与 (a, b, c) 是否为其偶排列（同向）。
        static (int, int, int) Canonical(int a, int b, int c, out bool even)
        {
            // 先转到最小顶点在首位（轮换不改方向），再看后两个是否升序。
            (int x, int y, int z) = a < b && a < c ? (a, b, c) : b < c ? (b, c, a) : (c, a, b);
            even = y < z;
            return even ? (x, y, z) : (x, z, y);
        }

        static double Len2(double[] p, int a, int b)
        {
            double dx = p[3 * a] - p[3 * b], dy = p[(3 * a) + 1] - p[(3 * b) + 1], dz = p[(3 * a) + 2] - p[(3 * b) + 2];
            return (dx * dx) + (dy * dy) + (dz * dz);
        }

        // 单精度面 (a, b, c) 相对 binary64 原面 (a0, b0, c0) 翻面（法线点积 < 0）或退化（叉积为零向量）。只决定哪些面要合并；合格与否仍由精确的自检判。
        static bool Inverted(double[] xyz, int a0, int b0, int c0, double[] f, int a, int b, int c)
        {
            DecalVec nf = (Vec(f, b) - Vec(f, a)).Cross(Vec(f, c) - Vec(f, a));
            if (nf.X == 0 && nf.Y == 0 && nf.Z == 0)
            {
                return true;
            }

            DecalVec nd = (Vec(xyz, b0) - Vec(xyz, a0)).Cross(Vec(xyz, c0) - Vec(xyz, a0));
            return nd.Dot(nf) < 0;
        }
    }

    /// <summary>自检：开边 ≠ 0、按壳（连通分量）自交、某壳有向体积 ≤ 0。返回不合格项数（0 为通过）。</summary>
    internal static int SelfCheck(DocumentMesh m) => SelfCheck(m, null);

    /// <summary>同上；相交的面对 (f, g)（<paramref name="m"/> 里的面序号，f &lt; g）若 <paramref name="excused"/> 为真则不算自交（覆盖网格两层的柱体重叠，见 <see
    /// cref="CoverLayers"/>）。</summary>
    internal static int SelfCheck(DocumentMesh m, Func<int, int, bool>? excused)
    {
        int nv = m.CoordinatesMm.Length / 3;
        int[] t = m.Triangles;
        int bad = MeshSplit.OpenEdges(nv, t) != 0 ? 1 : 0;
        var parent = new int[nv];
        for (int i = 0; i < nv; i++)
        {
            parent[i] = i;
        }

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        for (int i = 0; i < t.Length; i += 3)
        {
            int a = Find(t[i]), b = Find(t[i + 1]), c = Find(t[i + 2]);
            parent[b] = a;
            parent[Find(c)] = a;
        }

        // 壳按根的序号升序；各壳独立判定，次序不影响结果。只有一个壳时直接用原网格（局部编号只是重排，坐标与共点关系相同）。
        var shellOf = new int[nv];
        Array.Fill(shellOf, -1);
        for (int i = 0; i < t.Length; i += 3)
        {
            shellOf[Find(t[i])] = 0;
        }

        int shells = 0;
        for (int v = 0; v < nv; v++)
        {
            if (shellOf[v] == 0)
            {
                shellOf[v] = ++shells;
            }
        }

        bool intersect = false, volume = false;
        double[] c3 = m.CoordinatesMm;
        if (shells == 1)
        {
            volume = !(SignedVolume(c3, t) > 0);
            intersect = SelfIntersection.DoesSelfIntersect(c3, t, excused);
            return bad + (intersect ? 1 : 0) + (volume ? 1 : 0);
        }

        var faceCount = new int[shells + 1];
        for (int i = 0; i < t.Length; i += 3)
        {
            faceCount[shellOf[Find(t[i])]]++;
        }

        var local = new int[nv];
        var stamp = new int[nv];
        for (int sh = 1; sh <= shells; sh++)
        {
            var tri = new int[faceCount[sh] * 3];
            var faceOf = new int[faceCount[sh]];
            var xyz = new List<double>();
            int k = 0, used = 0;
            for (int i = 0; i < t.Length; i += 3)
            {
                if (shellOf[Find(t[i])] != sh)
                {
                    continue;
                }

                faceOf[k / 3] = i / 3;

                for (int j = 0; j < 3; j++)
                {
                    int v = t[i + j];
                    if (stamp[v] != sh)
                    {
                        stamp[v] = sh;
                        local[v] = used++;
                        xyz.Add(c3[3 * v]);
                        xyz.Add(c3[(3 * v) + 1]);
                        xyz.Add(c3[(3 * v) + 2]);
                    }

                    tri[k++] = local[v];
                }
            }

            double[] p = [.. xyz];
            volume |= !(SignedVolume(p, tri) > 0);
            intersect |= !intersect && SelfIntersection.DoesSelfIntersect(p, tri, excused is null ? null : (f, g) => excused(faceOf[f], faceOf[g]));
        }

        return bad + (intersect ? 1 : 0) + (volume ? 1 : 0);
    }

    /// <summary>六倍有向体积（按三角形次序累加）。</summary>
    private static double SignedVolume(double[] p, int[] tri)
    {
        double vol = 0;
        for (int i = 0; i < tri.Length; i += 3)
        {
            DecalVec a = Vec(p, tri[i]), b = Vec(p, tri[i + 1]), c = Vec(p, tri[i + 2]);
            vol += a.Dot(b.Cross(c));
        }

        return vol;
    }
}
