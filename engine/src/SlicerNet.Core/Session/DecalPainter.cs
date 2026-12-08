using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Paint;

namespace SlicerNet.Core.Session;

/// <summary>
/// 投影贴花的派生着色（D-DCL-002 4.5）：贴花颜色写成宿主零件的派生三角形涂色（有效涂色 = 基础涂色 + 贴花颜色）。
/// 每个贴花 × 每个组 × 每个宿主零件一次 <c>SelectPatch</c>，眼与卡片中心先变换到零件网格坐标〔Neotko GLGizmoPainterBase.cpp 2518–2581 <c>decal_apply</c>〕；
/// 可见性射线照 4.4 的遮挡网格实现〔Neotko 同文件 4296–4328 <c>make_visibility_test_toward</c>，非穿透分支〕。宿主零件之间并行，结果与并行度无关。
/// </summary>
internal static class DecalPainter
{
    public const int Version = 1;

    public const long SplitBudget = 1_500_000;

    public const double DefaultEdge = 0.05, MinEdge = 0.01, MaxEdge = 0.2;

    public const int MaxGroups = 64;

    public const string NoHostMessage = "Projected decals need a model part in the object";
    public const string ScaleMessage = "The object is scaled too large for the decal edge precision";
    public const string BudgetMessage = "Decal detail exceeds the limit for this surface; increase the decal edge precision (edge)";

    /// <summary>（测试用）强制串行。</summary>
    internal static bool Serial { get; set; }

    internal static long? BudgetOverride { get; set; }

    /// <summary>一个宿主零件的结果：零件下标、基础串 b_h 与有效串 e_h（都已规整：全空为空数组）。</summary>
    internal readonly record struct HostPaint(int Volume, ImmutableArray<string?> Base, ImmutableArray<string?> Effective);

    /// <summary>派生结果：各宿主零件（零件次序）与各投影贴花的着色叶数（按贴花 Key，只供 decal-edit 判"未落到表面"）。</summary>
    internal sealed record PaintResult(ImmutableArray<HostPaint> Hosts, ImmutableDictionary<Guid, long> Landed);

    /// <summary>宿主零件：非派生的模型零件（照 Neotko 涂色器只涂模型零件〔GLGizmosCommon.cpp 223〕）。</summary>
    internal static bool IsHost(DocumentVolume v) => v.Derived is null && v.Type == DocumentVolumeType.ModelPart;

    /// <summary>贴花的边界精度 ε（mm）；参数不合抛 <see cref="DecalDeriveException"/>。有体积组的贴花其余参数由 <see cref="DecalSolid.Check"/> 校验，这里只读 edge。</summary>
    internal static double Edge(DocumentDecal d)
    {
        double edge = DefaultEdge;
        bool solid = DecalGroups.HasVolume(d);
        foreach (KeyValuePair<string, string> kv in d.Params)
        {
            if (solid && kv.Key != "edge")
            {
                continue;
            }

            if (kv.Key != "edge" || !double.TryParse(kv.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out edge) || !double.IsFinite(edge)
                || edge < MinEdge || edge > MaxEdge)
            {
                throw new DecalDeriveException("Projected decal params allow only edge 0.01..0.2 mm", d.Key);
            }
        }

        return edge;
    }

    /// <summary>
    /// 投影贴花的组合规则：放置参数存在，1–64 组、全为 paint、耗材 0–255、图形有效。
    /// 耗材 0 只由耗材重映射产生（该组的槽位被删）：按 NONE 着色，即贴花区回到各宿主零件自身的耗材，同被删槽位的用户涂色（<see cref="PaintStroke.Remap"/>）。
    /// </summary>
    internal static void Check(DocumentDecal d)
    {
        if (DecalGroups.HasVolume(d))
        {
            if (DecalSolid.Check(d, out _) is { } error)
            {
                throw new DecalDeriveException(error.TrimEnd('.'), d.Key);
            }

            return;
        }

        if (d.Placement.Projection is null)
        {
            throw new DecalDeriveException("Projected decal has no placement", d.Key);
        }

        if (d.Groups.IsDefaultOrEmpty || d.Groups.Length > MaxGroups)
        {
            throw new DecalDeriveException("Projected decal needs 1..64 colour groups", d.Key);
        }

        foreach (DecalGroup g in d.Groups)
        {
            if (g.Effect != "paint" || g.Filament < 0 || g.Filament > (int)EnforcerBlockerType.ExtruderMax)
            {
                throw new DecalDeriveException("Projected decal groups need effect paint and a filament 0..255", d.Key);
            }

            if (!double.IsFinite(g.Scale) || g.Scale <= 0 || g.Polygons.IsDefaultOrEmpty)
            {
                throw new DecalDeriveException("Decal has no printable outline", d.Key);
            }
        }
    }

    /// <summary>派生物体全部投影贴花的着色；失败抛 <see cref="DecalDeriveException"/>（带失败贴花的 Key）。</summary>
    public static PaintResult Paint(DocumentObject o) => Paint(o, null);

    /// <summary>同下，不可取消。</summary>
    public static PaintResult Paint(DocumentObject o, IReadOnlyDictionary<Guid, List<PolygonMask2D>>? overrides) => Paint(o, overrides, System.Threading.CancellationToken.None);

    /// <summary>
    /// 同上；<paramref name="overrides"/> 给出的贴花（按 Key）改用给定的组掩码（有体积组的贴花传入差集后的 paint 组掩码，其余组为空掩码）。
    /// </summary>
    /// <remarks>可取消：每个宿主零件、每个贴花组之前检查，取消抛 <see cref="OperationCanceledException"/>。</remarks>
    public static PaintResult Paint(DocumentObject o, IReadOnlyDictionary<Guid, List<PolygonMask2D>>? overrides, System.Threading.CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(o);
        var decals = new List<DocumentDecal>();
        foreach (DocumentDecal d in o.Decals)
        {
            if (d.Placement.Kind == DecalPlacementKind.Projection && (DecalGroups.HasPaint(d) || !DecalGroups.HasVolume(d)))
            {
                decals.Add(d);
            }
        }

        if (decals.Count == 0)
        {
            return new PaintResult([], ImmutableDictionary<Guid, long>.Empty);
        }

        // 1 宿主列表（零件次序）。
        var hosts = new List<int>();
        for (int v = 0; v < o.Volumes.Length; v++)
        {
            if (IsHost(o.Volumes[v]))
            {
                hosts.Add(v);
            }
        }

        if (hosts.Count == 0)
        {
            throw new DecalDeriveException(NoHostMessage, decals[0].Key);
        }

        var geometry = new List<(float[] Vertices, int[] Triangles, Affine34 Transform)>(hosts.Count);
        foreach (int v in hosts)
        {
            DocumentVolume vol = o.Volumes[v];
            geometry.Add((Vertices(vol.Mesh), vol.Mesh.Triangles, vol.Transform));
        }

        // 3 每个贴花：射影、各组掩码、遮挡网格（物体级共用、只读）、ε。
        var prepared = new List<Prepared>(decals.Count);
        foreach (DocumentDecal d in decals)
        {
            Check(d);
            double edge = Edge(d);
            DecalFrame frame = d.Placement.Projection!.ObjectToSvg();
            List<PolygonMask2D> masks = overrides is not null && overrides.TryGetValue(d.Key, out List<PolygonMask2D>? given) ? given
                : DecalGroups.HasVolume(d) ? DecalSolid.PaintMasks(d) : Masks(d);
            (double, double, double, double) bounds = (double.PositiveInfinity, double.PositiveInfinity, double.NegativeInfinity, double.NegativeInfinity);
            foreach (PolygonMask2D m in masks)
            {
                if (!m.Empty)
                {
                    (float x0, float y0, float x1, float y1) = m.Bounds;
                    bounds = (Math.Min(bounds.Item1, x0), Math.Min(bounds.Item2, y0), Math.Max(bounds.Item3, x1), Math.Max(bounds.Item4, y1));
                }
            }

            DecalOcclusion? occlusion = double.IsFinite(bounds.Item1) ? new DecalOcclusion(frame, geometry, bounds) : null;
            prepared.Add(new Prepared(d, edge, frame, masks, occlusion));
        }

        double sI = InstanceScale(o);
        var results = new HostPaint[hosts.Count];
        var landed = new long[hosts.Count, decals.Count];
        var failures = new (int Decal, int Group, string Message)?[hosts.Count];
        void Run(int k)
        {
            DecalSolid.Checkpoint("paint-host", cancel);
            (HostPaint? paint, (int, int, string)? failure) = PaintHost(o.Volumes[hosts[k]], hosts[k], k, geometry[k], prepared, sI, landed, cancel);
            if (failure is not null)
            {
                failures[k] = failure;
            }
            else
            {
                results[k] = paint!.Value;
            }
        }

        if (Serial || hosts.Count == 1)
        {
            for (int k = 0; k < hosts.Count; k++)
            {
                Run(k);
            }
        }
        else
        {
            try
            {
                Parallel.For(0, hosts.Count, new ParallelOptions { CancellationToken = cancel }, Run);
            }
            catch (AggregateException) when (cancel.IsCancellationRequested)
            {
                // 某个宿主零件在检查点停下：下面统一抛取消。
            }

            cancel.ThrowIfCancellationRequested();
        }

        // 失败按串行次序（贴花、组、宿主）取第一个：各宿主的操作序列互不相干，所以与串行跑出的第一个失败相同。
        (int Decal, int Group, int Host, string Message)? first = null;
        for (int k = 0; k < hosts.Count; k++)
        {
            if (failures[k] is { } f && (first is null || (f.Decal, f.Group, k).CompareTo((first.Value.Decal, first.Value.Group, first.Value.Host)) < 0))
            {
                first = (f.Decal, f.Group, k, f.Message);
            }
        }

        if (first is { } fail)
        {
            throw new DecalDeriveException(fail.Message, decals[fail.Decal].Key);
        }

        ImmutableDictionary<Guid, long>.Builder counts = ImmutableDictionary.CreateBuilder<Guid, long>();
        for (int j = 0; j < decals.Count; j++)
        {
            long n = 0;
            for (int k = 0; k < hosts.Count; k++)
            {
                n += landed[k, j];
            }

            counts[decals[j].Key] = n;
        }

        return new PaintResult([.. results], counts.ToImmutable());
    }

    private sealed record Prepared(DocumentDecal Decal, double Edge, DecalFrame Frame, List<PolygonMask2D> Masks, DecalOcclusion? Occlusion);

    // 2、3、4：一个宿主零件跑全部贴花与组。
    private static (HostPaint?, (int, int, string)?) PaintHost(
        DocumentVolume vol, int volumeIndex, int hostIndex, (float[] Vertices, int[] Triangles, Affine34 Transform) g, List<Prepared> prepared, double sI, long[,] landed,
        System.Threading.CancellationToken cancel)
    {
        int triangles = vol.Mesh.TriangleCount;
        ImmutableArray<string?> b = PaintEdit.Strings(vol, PaintTarget.Color);
        var selector = new TriangleSelector(g.Vertices, g.Triangles) { SplitBudget = BudgetOverride ?? SplitBudget, CountLanding = true };
        if (PaintRender.Data(b) is { } data)
        {
            selector.Deserialize(data);
        }
        else
        {
            selector.Reset();
        }

        Affine34 p = g.Transform;
        Affine34 linear = p with { A03 = 0, A13 = 0, A23 = 0 };
        Affine34 inverse = Inverse(p);
        bool uniform = TriangleSelector.Cursor.IsUniformScaling(p);
        var touched = new bool[triangles];
        for (int j = 0; j < prepared.Count; j++)
        {
            Prepared d = prepared[j];

            double eh = uniform ? d.Edge / (sI * Sigma(p)) : d.Edge / sI;
            if (!(eh >= 1e-3))
            {
                return (null, (j, -1, ScaleMessage));
            }

            selector.SetEdgeLimit((float)eh);
            DecalProjection proj = d.Decal.Placement.Projection!;
            DecalVec eye = d.Frame.Eye;
            (double ex, double ey, double ez) = inverse.Apply(eye.X, eye.Y, eye.Z);
            (double cx, double cy, double cz) = inverse.Apply(proj.Centre.X, proj.Centre.Y, proj.Centre.Z);
            var eyeMesh = new Vec3f((float)ex, (float)ey, (float)ez);
            var centreMesh = new Vec3f((float)cx, (float)cy, (float)cz);

            // 点可见性缓存：按零件 × 贴花一份，键为网格坐标的单精度三坐标〔Neotko 4256–4265〕。
            var cache = new Dictionary<(float, float, float), bool>();
            DecalOcclusion.Scratch? scratch = d.Occlusion?.NewScratch();
            Func<Vec3f, bool>? visibility = d.Occlusion is null ? null : point =>
            {
                if (cache.TryGetValue((point.X, point.Y, point.Z), out bool known))
                {
                    return known;
                }

                (double x, double y, double z) = p.Apply(point.X, point.Y, point.Z);
                bool seen = d.Occlusion.PointSeen(x, y, z, scratch!);
                cache[(point.X, point.Y, point.Z)] = seen;
                return seen;
            };

            selector.LandedLeaves = 0;
            for (int gi = 0; gi < d.Masks.Count; gi++)
            {
                if (d.Masks[gi].Empty)
                {
                    continue;
                }

                DecalSolid.Checkpoint("paint-group", cancel);

                var cursor = new TriangleSelector.DecalCursor(eyeMesh, centreMesh, d.Frame, d.Masks[gi], p, (float)eh, d.Occlusion, hostIndex)
                {
                    VisibilityTest = visibility,
                };
                try
                {
                    selector.SelectPatch(0, cursor, (EnforcerBlockerType)(short)d.Decal.Groups[gi].Filament, linear, true, touched: touched);
                }
                catch (SplitBudgetExceededException)
                {
                    return (null, (j, gi, BudgetMessage));
                }
            }

            landed[hostIndex, j] = selector.LandedLeaves;
        }

        ImmutableArray<string?> serialized = PaintStroke.ToStrings(selector.Serialize(), triangles);
        var e = new string?[triangles];
        for (int t = 0; t < triangles; t++)
        {
            e[t] = touched[t] ? (serialized.IsEmpty ? null : serialized[t]) : (b.IsEmpty ? null : b[t]);
        }

        ImmutableArray<string?> effective = DecalDerivation.AllBlank([.. e]) ? [] : [.. e];
        return (new HostPaint(volumeIndex, DecalDerivation.AllBlank(b) ? [] : b, effective), null);
    }

    internal static (double X, double Y) GraphicCentre(DocumentDecal d)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (DecalGroup g in d.Groups)
        {
            foreach (DecalPolygon poly in g.Polygons.IsDefault ? [] : g.Polygons)
            {
                foreach (ImmutableArray<Point2> ring in Rings(poly))
                {
                    foreach (Point2 pt in ring)
                    {
                        double x = pt.X * g.Scale, y = pt.Y * g.Scale;
                        minX = Math.Min(minX, x);
                        maxX = Math.Max(maxX, x);
                        minY = Math.Min(minY, y);
                        maxY = Math.Max(maxY, y);
                    }
                }
            }
        }

        return ((minX + maxX) / 2, (minY + maxY) / 2);
    }

    internal static double[]? GraphicBounds(DocumentDecal d)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (DecalGroup g in d.Groups.IsDefault ? [] : d.Groups)
        {
            foreach (DecalPolygon poly in g.Polygons.IsDefault ? [] : g.Polygons)
            {
                foreach (ImmutableArray<Point2> ring in Rings(poly))
                {
                    foreach (Point2 pt in ring)
                    {
                        double x = pt.X * g.Scale, y = pt.Y * g.Scale;
                        minX = Math.Min(minX, x);
                        maxX = Math.Max(maxX, x);
                        minY = Math.Min(minY, y);
                        maxY = Math.Max(maxY, y);
                    }
                }
            }
        }

        if (minX > maxX)
        {
            return null;
        }

        double cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;
        return [minX - cx, minY - cy, maxX - cx, maxY - cy];
    }

    /// <summary>各组的掩码（图形坐标：组 g 的整数点 (X, Y) → (X·Scale_g − cx, Y·Scale_g − cy)，(cx, cy) 为全部组全部点的毫米包围盒中心）。</summary>
    internal static List<PolygonMask2D> Masks(DocumentDecal d)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (DecalGroup g in d.Groups)
        {
            foreach (DecalPolygon poly in g.Polygons)
            {
                foreach (ImmutableArray<Point2> ring in Rings(poly))
                {
                    foreach (Point2 pt in ring)
                    {
                        double x = pt.X * g.Scale, y = pt.Y * g.Scale;
                        minX = Math.Min(minX, x);
                        maxX = Math.Max(maxX, x);
                        minY = Math.Min(minY, y);
                        maxY = Math.Max(maxY, y);
                    }
                }
            }
        }

        double cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;
        var masks = new List<PolygonMask2D>(d.Groups.Length);
        foreach (DecalGroup g in d.Groups)
        {
            var rings = new List<IReadOnlyList<(double X, double Y)>>();
            var holes = new List<bool>();
            foreach (DecalPolygon poly in g.Polygons)
            {
                bool hole = false;
                foreach (ImmutableArray<Point2> ring in Rings(poly))
                {
                    var r = new (double X, double Y)[ring.Length];
                    for (int i = 0; i < ring.Length; i++)
                    {
                        r[i] = ((ring[i].X * g.Scale) - cx, (ring[i].Y * g.Scale) - cy);
                    }

                    rings.Add(r);
                    holes.Add(hole);
                    hole = true;
                }
            }

            masks.Add(new PolygonMask2D(rings, holes));
        }

        return masks;
    }

    // 外环在前、孔随后。
    private static IEnumerable<ImmutableArray<Point2>> Rings(DecalPolygon p)
    {
        yield return p.Contour.IsDefault ? [] : p.Contour;
        foreach (ImmutableArray<Point2> h in p.Holes.IsDefault ? [] : p.Holes)
        {
            yield return h.IsDefault ? [] : h;
        }
    }

    internal static double Sigma(Affine34 a)
    {
        ReadOnlySpan<double> m = [a.A00, a.A01, a.A02, a.A10, a.A11, a.A12, a.A20, a.A21, a.A22];
        double best = 0;
        for (int i = 0; i < 3; i++)
        {
            double row = 0;
            for (int j = 0; j < 3; j++)
            {
                double gij = (m[i] * m[j]) + (m[3 + i] * m[3 + j]) + (m[6 + i] * m[6 + j]);
                row += Math.Abs(gij);
            }

            best = Math.Max(best, row);
        }

        return Math.Sqrt(best);
    }

    /// <summary>s_I：全部实例线性部分的 σ̂ 的最大值（没有实例时为 1）。</summary>
    internal static double InstanceScale(DocumentObject o)
    {
        if (o.Instances.IsDefaultOrEmpty)
        {
            return 1;
        }

        double s = 0;
        foreach (DocumentInstance i in o.Instances)
        {
            s = Math.Max(s, Sigma(i.Transform));
        }

        return s;
    }

    /// <summary>仿射逆（余子式）。</summary>
    internal static Affine34 Inverse(Affine34 t)
    {
        double c00 = (t.A11 * t.A22) - (t.A12 * t.A21);
        double c01 = (t.A12 * t.A20) - (t.A10 * t.A22);
        double c02 = (t.A10 * t.A21) - (t.A11 * t.A20);
        double det = (t.A00 * c00) + (t.A01 * c01) + (t.A02 * c02);
        double i = 1.0 / det;
        double i00 = c00 * i, i01 = ((t.A02 * t.A21) - (t.A01 * t.A22)) * i, i02 = ((t.A01 * t.A12) - (t.A02 * t.A11)) * i;
        double i10 = c01 * i, i11 = ((t.A00 * t.A22) - (t.A02 * t.A20)) * i, i12 = ((t.A02 * t.A10) - (t.A00 * t.A12)) * i;
        double i20 = c02 * i, i21 = ((t.A01 * t.A20) - (t.A00 * t.A21)) * i, i22 = ((t.A00 * t.A11) - (t.A01 * t.A10)) * i;
        return new Affine34(
            i00, i01, i02, -((i00 * t.A03) + (i01 * t.A13) + (i02 * t.A23)),
            i10, i11, i12, -((i10 * t.A03) + (i11 * t.A13) + (i12 * t.A23)),
            i20, i21, i22, -((i20 * t.A03) + (i21 * t.A13) + (i22 * t.A23)));
    }

    private static float[] Vertices(DocumentMesh mesh)
    {
        var v = new float[mesh.CoordinatesMm.Length];
        for (int i = 0; i < v.Length; i++)
        {
            v[i] = (float)mesh.CoordinatesMm[i];
        }

        return v;
    }
}
