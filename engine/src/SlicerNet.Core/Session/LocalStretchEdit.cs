using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Mesh.Cut;
using SlicerNet.Core.Paint;

namespace SlicerNet.Core.Session;

/// <summary>局部拉伸的参数：拉伸方向 <see cref="Direction"/>（世界坐标的单位向量）、段的两个平面 <see cref="From"/> &lt; <see cref="To"/>（世界坐标里沿方向的位置 t = 方向 · 世界点）
/// 与新段长 <see cref="Length"/>，单位毫米。</summary>
public sealed record StretchSpec(double DirectionX, double DirectionY, double DirectionZ, double From, double To, double Length)
{
    /// <summary>沿方向的分段线性映射：t ≤ a 不动，t ≥ b 平移 d，段内线性。</summary>
    public double Map(double t)
    {
        double a = From, b = To;
        double d = Length - (b - a);
        return t <= a ? t : t >= b ? t + d : a + ((t - a) * Length / (b - a));
    }

    /// <summary>世界坐标沿某轴（0 X、1 Y、2 Z）的方向。</summary>
    public static StretchSpec Along(int axis, double from, double to, double length) =>
        new(axis == 0 ? 1 : 0, axis == 1 ? 1 : 0, axis == 2 ? 1 : 0, from, to, length);
}

/// <summary>一个对象的拉伸坐标：实例矩阵 I = L·x + T 下，世界的 t = D·(L p + T) = n·p + c（n = Lᵀ D）；沿 D 移动 δ 在对象坐标里是 δ·u（u = L⁻¹ D）。分割在"内核坐标"（行为 e1、e2、n̂
/// 的旋转）里做，平面 t = a 落在 z = (a − c)/|n|，取单精度；n̂ 为坐标轴时旋转是坐标轮换，不舍入。</summary>
internal sealed record StretchFrame(StretchSpec Spec, double[] E1, double[] E2, double[] N, double NormN, double C, double[] U, float ZA, float ZB)
{
    public static StretchFrame? Of(StretchSpec spec, Affine34 instance)
    {
        double dx = spec.DirectionX, dy = spec.DirectionY, dz = spec.DirectionZ;
        double[] n =
        [
            (instance.A00 * dx) + (instance.A10 * dy) + (instance.A20 * dz),
            (instance.A01 * dx) + (instance.A11 * dy) + (instance.A21 * dz),
            (instance.A02 * dx) + (instance.A12 * dy) + (instance.A22 * dz),
        ];
        double norm = Math.Sqrt((n[0] * n[0]) + (n[1] * n[1]) + (n[2] * n[2]));
        Affine34 inverse = DecalPainter.Inverse(instance with { A03 = 0, A13 = 0, A23 = 0 });
        if (!(norm > 1e-12) || !double.IsFinite(norm) || !inverse.IsFinite)
        {
            return null;
        }

        double[] nh = [n[0] / norm, n[1] / norm, n[2] / norm];
        double[] e1 = Math.Abs(nh[2]) < 0.9 ? Unit(-nh[1], nh[0], 0) : Unit(0, nh[2], -nh[1]); // Z × n̂，n̂ 近 Z 时 n̂ × X
        double[] e2 = [(nh[1] * e1[2]) - (nh[2] * e1[1]), (nh[2] * e1[0]) - (nh[0] * e1[2]), (nh[0] * e1[1]) - (nh[1] * e1[0])];
        double c = (dx * instance.A03) + (dy * instance.A13) + (dz * instance.A23);
        (double ux, double uy, double uz) = inverse.Apply(dx, dy, dz);
        return new(spec, e1, e2, nh, norm, c, [ux, uy, uz], (float)((spec.From - c) / norm), (float)((spec.To - c) / norm));

        static double[] Unit(double x, double y, double z)
        {
            double l = Math.Sqrt((x * x) + (y * y) + (z * z));
            return [x / l, y / l, z / l];
        }
    }

    /// <summary>对象坐标点的世界 t。</summary>
    public double T(double x, double y, double z) => (NormN * ((N[0] * x) + (N[1] * y) + (N[2] * z))) + C;

    /// <summary>对象坐标 → 内核坐标（e1·p, e2·p, n̂·p）。</summary>
    public (double X, double Y, double Z) ToKernel(double x, double y, double z) =>
        ((E1[0] * x) + (E1[1] * y) + (E1[2] * z), (E2[0] * x) + (E2[1] * y) + (E2[2] * z), (N[0] * x) + (N[1] * y) + (N[2] * z));

    /// <summary>内核坐标 → 对象坐标（旋转的转置）。</summary>
    public (double X, double Y, double Z) FromKernel(double a, double b, double z) =>
        ((E1[0] * a) + (E2[0] * b) + (N[0] * z), (E1[1] * a) + (E2[1] * b) + (N[1] * z), (E1[2] * a) + (E2[2] * b) + (N[2] * z));
}

/// <summary><c>model-local-stretch</c> 的一次请求（已过形状检查）。</summary>
public sealed record LocalStretchRequest(int ObjectIndex, StretchSpec Stretch, string OwnedPath);

/// <summary>局部拉伸（S-WRK-001）：对象的一段沿一个世界方向拉长或缩短，其余部分形状不变（本库自己的功能，原版只有整体缩放）。跨过平面的三角形用切割内核的逐面分割（<see cref="MeshCut.Split"/>）只分割不分开，
/// 再按分段线性映射改沿轴坐标；全部零件同一映射，涂色保留。对象须恰一个实例；改完落床；ID 与列表次序不变。只建候选，不发布。</summary>
public static class LocalStretchEdit
{
    public const string Command = "model-local-stretch";

    public const string ProjectCommand = "project-local-stretch";

    public const string ShapeMessage = "model-local-stretch takes object (scene summary index), stretch {axis, from, to, length} and ownedPath.";

    public const string PathMessage = "model-local-stretch requires a new absolute owned .3mf path.";

    public const string ProjectShapeMessage = "Project local stretch requires the exact authority binding, objectId and stretch.";

    public const string StretchMessage = "stretch takes direction [x, y, z] (a unit world vector), from < to and length > 0 (finite world millimetres).";

    public const string OutsideMessage = "Stretch target outside model";

    public const string InstancesMessage = "Local stretch requires an object with exactly one instance";

    public const string HeightsMessage = "Local stretch of objects with height-range settings or variable layer heights is not supported";

    public const string PlanesMessage = "Stretch planes must lie within the object's extent along the axis";

    public const string LengthMessage = "Stretch length is out of range";

    public const string BrokenMessage = "Local stretch produced an open or invalid mesh; the original model was kept";

    public const string UnchangedMessage = "Stretch length equals the section length; the model would not change";

    /// <summary>坐标绝对值上限（毫米；单精度在 1e5 处的间距约 0.008 mm）。</summary>
    public const double MaxCoordinate = 1e5;

    /// <summary>原段长与新段长的下限（毫米，对象坐标）。</summary>
    public const double MinLength = 0.01;

    /// <summary>平面贴在对象端面上时的容差（毫米，同内核 <c>is_equal</c>）。</summary>
    public const double PlaneTolerance = 1e-3;

    /// <summary>内核里切面 |z| 的上限：单精度在 8192 处的间距约 0.001 mm（不超过吸附容差），切面附近的顶点按单精度判哪一侧不会错。</summary>
    private const float MaxKernelPlane = 8192f;

    /// <summary>吸附容差（同内核 <c>is_equal</c>）。</summary>
    private const double SnapTolerance = 1e-3;

    private const int MaxPayloadBytes = 64 * 1024;

    private static readonly string[] Fields = ["object", "stretch", "ownedPath"];

    private static readonly string[] StretchFields = ["direction", "from", "to", "length"];

    private static readonly PaintTarget[] Targets = [PaintTarget.Color, PaintTarget.Support, PaintTarget.Seam, PaintTarget.FuzzySkin];

    // ---------------------------------------------------------------- 载荷

    /// <summary>模型模式载荷：恰为 object、stretch、ownedPath，UTF-8 不超过 64 KiB；owned 路径须是新的绝对 .3mf 路径、父目录存在。</summary>
    public static LocalStretchRequest? Parse(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        if (!ExactFields(payload, Fields) || Encoding.UTF8.GetByteCount(payload.GetRawText()) > MaxPayloadBytes
            || payload.GetProperty("object") is not { ValueKind: JsonValueKind.Number } o || !o.TryGetInt32(out int objectIndex) || objectIndex < 0
            || payload.GetProperty("ownedPath") is not { ValueKind: JsonValueKind.String } owned)
        {
            return null;
        }

        if (ParseStretch(payload.GetProperty("stretch"), out error) is not { } spec)
        {
            return null;
        }

        string text = owned.GetString()!;
        error = PathMessage;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32768 || text.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(text)
            || InstanceTransformEdit.CheckOwnedPath(text, out string? full) is not null)
        {
            return null;
        }

        error = null;
        return new LocalStretchRequest(objectIndex, spec, full!);
    }

    /// <summary>
    /// <c>stretch</c>：恰为 direction（3 个有限数，长度与 1 相差不超过 1e-6）、from、to、length；三个数有限、绝对值 ≤ 1e5，length &gt; 0，from &lt; to。
    /// 不合时 null。方向按长度归一。
    /// </summary>
    public static StretchSpec? ParseStretch(JsonElement value, out string? error)
    {
        error = StretchMessage;
        if (!ExactFields(value, StretchFields) || value.GetProperty("direction") is not { ValueKind: JsonValueKind.Array } direction
            || direction.GetArrayLength() != 3
            || !Number(value, "from", out double from) || !Number(value, "to", out double to) || !Number(value, "length", out double length)
            || !(length > 0) || !(from < to))
        {
            return null;
        }

        var d = new double[3];
        for (int i = 0; i < 3; i++)
        {
            if (direction[i].ValueKind != JsonValueKind.Number || !direction[i].TryGetDouble(out d[i]) || !double.IsFinite(d[i]))
            {
                return null;
            }
        }

        double norm = Math.Sqrt((d[0] * d[0]) + (d[1] * d[1]) + (d[2] * d[2]));
        if (!(Math.Abs(norm - 1) <= 1e-6))
        {
            return null;
        }

        error = null;
        return new StretchSpec(d[0] / norm, d[1] / norm, d[2] / norm, from, to, length);

        static bool Number(JsonElement e, string key, out double n)
        {
            n = 0;
            JsonElement v = e.GetProperty(key);
            return v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out n) && double.IsFinite(n) && Math.Abs(n) <= MaxCoordinate;
        }
    }

    // ---- 模型模式 ----

    /// <summary>模型模式：盘成员按位置算，对象的实例在锁定盘上时拒绝。其余见 <see cref="Build"/>。</summary>
    public static SessionOutcome Apply(DocumentState current, LocalStretchRequest r)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(r);
        if (r.ObjectIndex >= current.Objects.Length)
        {
            return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
        }

        if (Precheck(current, r.ObjectIndex, r.Stretch) is { } refused)
        {
            return refused;
        }

        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        int?[][] membership = InstanceTransformEdit.Membership(current.Objects, layout);
        foreach (int? plate in membership[r.ObjectIndex])
        {
            if (InstanceTransformEdit.IsLocked(current, layout, plate))
            {
                return SessionOutcome.Fail("InvalidArgument", InstanceTransformEdit.LockedPlateMessage);
            }
        }

        return Build(current, r.ObjectIndex, r.Stretch);
    }

    // ---- 工程模式 ----

    /// <summary>工程模式（<c>project-local-stretch</c>）：<paramref name="objectId"/> 为对象实体 ID。实例的盘取存储的成员表（须唯一），锁定时拒绝；ID 与盘成员表不变。</summary>
    public static ProjectGeomOutcome Project(DocumentState state, ProjectFacts facts, ulong objectId, JsonElement stretch)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", ProjectGeomEdit.Unsupported);
        }

        if (ParseStretch(stretch, out string? error) is not { } spec)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", error);
        }

        int index = -1;
        for (int o = 0; o < state.Objects.Length; o++)
        {
            if (state.Objects[o].Id == objectId)
            {
                index = o;
                break;
            }
        }

        if (objectId == 0 || index < 0)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", ProjectGeomEdit.UnknownIdentity);
        }

        if (Precheck(state, index, spec) is { } refused)
        {
            return ProjectGeomOutcome.Fail(refused);
        }

        DocumentObject obj = state.Objects[index];
        foreach (DocumentInstance inst in obj.Instances)
        {
            if (ProjectGeomEdit.MemberPlate(state, obj.Id, inst.Id, out string? memberError) is not { } plate)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", memberError);
            }

            if (plate.Locked)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", InstanceTransformEdit.LockedPlateMessage);
            }
        }

        SessionOutcome built = Build(state, index, spec);
        if (!built.Succeeded || built.State is not { } candidate)
        {
            return ProjectGeomOutcome.Fail(built);
        }

        return ProjectGeomEdit.ValidatePlates(candidate, facts, "ConfigurationInvalid") is { } invalid ? invalid : ProjectGeomOutcome.Ok(candidate);
    }

    // ---------------------------------------------------------------- 前提

    /// <summary>贴花、实例数、层高曲线与高度范围、平面位置与长度，新段长与原段长相差不到 <see cref="PlaneTolerance"/>（形状不变）时拒绝；通过时 null。</summary>
    internal static SessionOutcome? Precheck(DocumentState s, int objectIndex, StretchSpec spec)
    {
        DocumentObject o = s.Objects[objectIndex];
        if (DecalGuards.RefuseStructural(o) is { } decals)
        {
            return decals; // 贴花的投影依赖宿主网格（同切割与单位换算）
        }

        if (o.Instances.Length != 1)
        {
            return SessionOutcome.Fail("Unsupported", InstancesMessage);
        }

        bool ranges = LayerRangesEdit.HasRanges(s, o, out bool unreadable);
        if (unreadable)
        {
            return SessionOutcome.Fail("IoError", CutInfo.UnreadableMessage);
        }

        if (ranges || !o.LayerHeightProfile.IsDefaultOrEmpty)
        {
            return SessionOutcome.Fail("Unsupported", HeightsMessage);
        }

        if (StretchFrame.Of(spec, o.Instances[0].Transform) is not { } frame || SolidRange(o, frame) is not { } range
            || !(spec.From >= range.Lo - PlaneTolerance) || !(spec.To <= range.Hi + PlaneTolerance))
        {
            return SessionOutcome.Fail("InvalidArgument", PlanesMessage);
        }

        double section = spec.To - spec.From;
        double grown = Math.Max(range.Hi, spec.To) + (spec.Length - section) - range.Lo;
        if (!(section >= MinLength) || !(spec.Length >= MinLength) || !(grown <= MaxCoordinate) || !(frame.ZA < frame.ZB)
            || !(Math.Max(Math.Abs(frame.ZA), Math.Abs(frame.ZB)) <= MaxKernelPlane))
        {
            return SessionOutcome.Fail("InvalidArgument", LengthMessage);
        }

        // 新段长等于原段长：形状不变（只多出碎面），不建候选、不占撤销步。
        if (Math.Abs(spec.Length - section) < PlaneTolerance)
        {
            return SessionOutcome.Fail("InvalidArgument", UnchangedMessage);
        }

        return null;
    }

    /// <summary>实体零件顶点（float，乘零件矩阵与实例矩阵）沿方向的世界范围；没有实体零件顶点时 null。</summary>
    internal static (double Lo, double Hi)? SolidRange(DocumentObject o, StretchFrame frame)
    {
        double lo = double.PositiveInfinity, hi = double.NegativeInfinity;
        foreach (DocumentVolume v in o.Volumes)
        {
            if (v.Type != DocumentVolumeType.ModelPart)
            {
                continue;
            }

            double[] c = v.Mesh.CoordinatesMm;
            for (int k = 0; k + 2 < c.Length; k += 3)
            {
                (double x, double y, double z) = v.Transform.Apply((float)c[k], (float)c[k + 1], (float)c[k + 2]);
                double t = frame.T(x, y, z);
                lo = Math.Min(lo, t);
                hi = Math.Max(hi, t);
            }
        }

        return double.IsFinite(lo) && double.IsFinite(hi) ? (lo, hi) : null;
    }

    // ---------------------------------------------------------------- 施行

    /// <summary>
    /// 拉伸对象 <paramref name="objectIndex"/> 的全部零件，切割对象标成"连接件已丢"，落床。分割后原来封闭的零件不封闭了、或坐标非有限时 ImportFailed，状态不变。
    /// 需要判断切割对象而源包读不出时 IoError。
    /// </summary>
    internal static SessionOutcome Build(DocumentState current, int objectIndex, StretchSpec spec)
    {
        DocumentObject obj = current.Objects[objectIndex];
        IReadOnlyDictionary<int, CutId>? cuts = null;
        if (obj is { SourceObject: > 0, CutState: CutState.FromSource } && current.Source is not null)
        {
            cuts = CutInfo.Table(current, out bool unreadable);
            if (unreadable)
            {
                return SessionOutcome.Fail("IoError", CutInfo.UnreadableMessage);
            }
        }

        if (StretchFrame.Of(spec, obj.Instances[0].Transform) is not { } frame)
        {
            return SessionOutcome.Fail("InvalidArgument", PlanesMessage);
        }

        ImmutableArray<DocumentVolume>.Builder volumes = obj.Volumes.ToBuilder();
        for (int v = 0; v < volumes.Count; v++)
        {
            if (StretchVolume(volumes[v], frame) is not { } stretched)
            {
                return SessionOutcome.Fail("ImportFailed", BrokenMessage);
            }

            volumes[v] = stretched;
        }

        obj = obj with { Volumes = volumes.MoveToImmutable() };
        if (obj.CutState == CutState.FromSource && cuts is not null && cuts.ContainsKey(obj.SourceObject))
        {
            obj = obj with { CutState = CutState.ConnectorsDropped }; // 同单位换算：重建的网格不带连接件
        }

        obj = VolumeReloadEdit.EnsureOnBed(obj);
        return SessionOutcome.Ok(current with { Objects = current.Objects.SetItem(objectIndex, obj) });
    }

    /// <summary>一个零件：网格乘零件矩阵 V 到对象坐标，转到内核坐标，离平面 1e-3 mm 内的顶点吸到平面上，在两个平面各分割一次，再写回零件本地坐标：原顶点加 (f(s) − t)·w（w = V⁻¹ u；段前的顶点不变，段后的只平移），
    /// 新顶点由内核坐标转回后加同一项。原来封闭、结果不封闭或坐标非有限时 null。浮雕元数据清掉。</summary>
    internal static DocumentVolume? StretchVolume(DocumentVolume volume, StretchFrame frame)
    {
        DocumentMesh mesh = volume.Mesh;
        if (mesh.TriangleCount == 0)
        {
            return volume;
        }

        StretchSpec spec = frame.Spec;
        Affine34 m = volume.Transform;
        Affine34 inverse = DecalPainter.Inverse(m);
        if (!inverse.IsFinite)
        {
            return null;
        }

        Affine34 linearInverse = inverse with { A03 = 0, A13 = 0, A23 = 0 };
        (double wx, double wy, double wz) = linearInverse.Apply(frame.U[0], frame.U[1], frame.U[2]);
        double[] c = mesh.CoordinatesMm;
        int n = c.Length / 3;
        var along = new double[n];
        var snapped = new double[n];
        var kernel = new float[n * 3];
        for (int i = 0; i < n; i++)
        {
            // 同切割：原版顶点为 float，乘矩阵时 cast<double>()。
            (double x, double y, double z) = m.Apply((float)c[3 * i], (float)c[(3 * i) + 1], (float)c[(3 * i) + 2]);
            (double k0, double k1, double k2) = frame.ToKernel(x, y, z);
            double t = along[i] = frame.T(x, y, z);
            float kz = (float)k2;
            snapped[i] = t;
            // 内核按单精度比（is_equal）：单精度下在容差内的也吸附，内核当作在平面上的顶点一定正好在平面上。吸附沿 u 移动（与写回同一方向），
            // 内核里的位置与写回后的位置是同一个点。
            bool onA = Near(k2, kz, frame.ZA);
            if (onA || Near(k2, kz, frame.ZB))
            {
                snapped[i] = onA ? spec.From : spec.To;
                double move = snapped[i] - t;
                (k0, k1, _) = frame.ToKernel(x + (move * frame.U[0]), y + (move * frame.U[1]), z + (move * frame.U[2]));
                kz = onA ? frame.ZA : frame.ZB;
            }

            kernel[3 * i] = (float)k0;
            kernel[(3 * i) + 1] = (float)k1;
            kernel[(3 * i) + 2] = kz;
        }

        int[] triangles = mesh.Triangles;
        CutSplit first = MeshCut.Split(kernel, triangles, frame.ZA);
        CutSplit second = MeshCut.Split(first.Vertices, first.Triangles, frame.ZB);
        int faces = second.Triangles.Length / 3;
        var parent = new int[faces];
        var whole = new bool[faces];
        for (int f = 0; f < faces; f++)
        {
            int middle = second.Parent[f];
            parent[f] = first.Parent[middle];
            whole[f] = second.Whole[f] && first.Whole[middle];
        }

        int total = second.Vertices.Length / 3;
        var coords = new double[total * 3];
        for (int i = 0; i < total; i++)
        {
            double lx, ly, lz, t, s;
            if (i < n)
            {
                (lx, ly, lz) = (c[3 * i], c[(3 * i) + 1], c[(3 * i) + 2]);
                (t, s) = (along[i], snapped[i]);
            }
            else
            {
                // 新顶点都在某个切面上（内核 z 正好为 ZA 或 ZB）：按那个切面映射，并沿 u 补上单精度舍入，落在映射后的切面上。
                float kz = second.Vertices[(3 * i) + 2];
                (double x, double y, double z) = frame.FromKernel(second.Vertices[3 * i], second.Vertices[(3 * i) + 1], kz);
                (lx, ly, lz) = inverse.Apply(x, y, z);
                t = frame.T(x, y, z);
                s = kz == frame.ZB ? spec.To : spec.From;
            }

            double shift = spec.Map(s) - t;
            if (shift != 0)
            {
                (lx, ly, lz) = (lx + (shift * wx), ly + (shift * wy), lz + (shift * wz));
            }

            if (!double.IsFinite(lx) || !double.IsFinite(ly) || !double.IsFinite(lz))
            {
                return null;
            }

            coords[3 * i] = lx;
            coords[(3 * i) + 1] = ly;
            coords[(3 * i) + 2] = lz;
        }

        if (MeshSplit.OpenEdges(n, triangles) == 0 && MeshSplit.OpenEdges(total, second.Triangles) != 0)
        {
            return null;
        }

        DocumentVolume result = volume with { Mesh = new DocumentMesh(coords, second.Triangles), Emboss = null };
        foreach (PaintTarget target in Targets)
        {
            ImmutableArray<string?> source = PaintEdit.Strings(volume, target);
            if (source.IsDefaultOrEmpty)
            {
                continue;
            }

            result = PaintEdit.WithStrings(result, target, Repaint(source, kernel, triangles, second, parent, whole));
        }

        return result;
    }

    /// <summary>内核 z 离平面 <paramref name="plane"/> 在吸附容差内（double 或单精度下，后者同内核 <c>is_equal</c>）。</summary>
    private static bool Near(double z, float zf, float plane) => Math.Abs(z - plane) <= SnapTolerance || MathF.Abs(zf - plane) <= (float)SnapTolerance;

    /// <summary>一个通道的串：原样留下的三角形取来源三角形的串；被分开的三角形按来源三角形逐个重投：来源三角形自己的涂色只投到它分出的那几个三角形上（映射之前、同一坐标里，几何重合），不会沾到别的面。</summary>
    private static ImmutableArray<string?> Repaint(
        ImmutableArray<string?> source, float[] sourceVertices, int[] sourceTriangles, CutSplit split, int[] parent, bool[] whole)
    {
        int faces = parent.Length;
        var result = new string?[faces];
        var children = new Dictionary<int, List<int>>();
        for (int f = 0; f < faces; f++)
        {
            if (whole[f])
            {
                result[f] = source[parent[f]];
            }
            else if (source[parent[f]] is { Length: > 0 })
            {
                if (!children.TryGetValue(parent[f], out List<int>? list))
                {
                    children.Add(parent[f], list = []);
                }

                list.Add(f);
            }
        }

        foreach ((int from, List<int> pieces) in children)
        {
            if (PaintRender.Data([source[from]]) is not { } data)
            {
                continue;
            }

            var one = new float[9];
            for (int k = 0; k < 3; k++)
            {
                Array.Copy(sourceVertices, 3 * sourceTriangles[(3 * from) + k], one, 3 * k, 3);
            }

            // 目标：只这几个三角形，顶点压缩成小数组。
            var index = new Dictionary<int, int>();
            var vertices = new List<float>();
            var triangles = new int[pieces.Count * 3];
            for (int q = 0; q < pieces.Count; q++)
            {
                for (int k = 0; k < 3; k++)
                {
                    int v = split.Triangles[(3 * pieces[q]) + k];
                    if (!index.TryGetValue(v, out int local))
                    {
                        index.Add(v, local = index.Count);
                        vertices.AddRange([split.Vertices[3 * v], split.Vertices[(3 * v) + 1], split.Vertices[(3 * v) + 2]]);
                    }

                    triangles[(3 * q) + k] = local;
                }
            }

            TriangleSplittingData remapped = TriangleSelector.RemapPainting(one, [0, 1, 2], data, [.. vertices], triangles, Affine34.Identity, null);
            if (remapped.Bitstream.Count == 0)
            {
                continue;
            }

            ImmutableArray<string?> strings = PaintStroke.ToStrings(remapped, pieces.Count);
            for (int q = 0; q < pieces.Count && q < strings.Length; q++)
            {
                result[pieces[q]] = strings[q];
            }
        }

        return [.. result];
    }

    private static bool ExactFields(JsonElement value, string[] fields)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var seen = new SortedSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty p in value.EnumerateObject())
        {
            if (Array.IndexOf(fields, p.Name) < 0 || !seen.Add(p.Name))
            {
                return false;
            }
        }

        return seen.Count == fields.Length;
    }
}
