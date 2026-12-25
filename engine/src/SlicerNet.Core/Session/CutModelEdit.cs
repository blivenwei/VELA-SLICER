using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Mdl.ThreeMf.Write;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Mesh.Cut;
using SlicerNet.Core.Paint;

namespace SlicerNet.Core.Session;

/// <summary>
/// cut-model 的一次请求。<see cref="Plane"/> 为世界坐标的刚体切平面，行优先 4×4。可选项（照 Bambu Studio <c>GLGizmoAdvancedCut::perform_cut</c>）：
/// <see cref="FlipUpper"/> / <see cref="FlipLower"/> 该半转 Rx(π)；<see cref="CutToParts"/> 两半作同一对象的部件；<see cref="SeparateHalves"/>
/// 两半都留时上半沿实例 X 让开。缺省都为假。<see cref="Groove"/> 不为 null 时是燕尾榫切割（<c>Cut::perform_with_groove</c>），此时
/// <see cref="CutToParts"/> 须为假。
/// </summary>
public sealed record CutModelRequest(
    int ObjectIndex, int InstanceIndex, ImmutableArray<double> Plane, bool KeepUpper, bool KeepLower, bool PlaceUpperOnCut, bool PlaceLowerOnCut, string OwnedPath,
    bool FlipUpper = false, bool FlipLower = false, bool CutToParts = false, bool SeparateHalves = false, CutGroove? Groove = null);

/// <summary>
/// 燕尾榫的凹槽（Bambu Studio 2.9.2.62 <c>struct Groove</c>，CutUtils.hpp 64–76）：长度 mm、角度弧度，同原版存 float。
/// <see cref="Depth"/> 沿切平面法向，<see cref="Width"/> 是榫头在上平面处的宽度（沿切平面 X），<see cref="FlapsAngle"/> 是两个翼面与切平面的夹角，
/// <see cref="Angle"/> 让两个翼面沿切平面 Y 对称收拢；两个容差是榫头比凹槽小的量。
/// </summary>
public sealed record CutGroove(float Depth, float Width, float FlapsAngle, float Angle, float DepthTolerance, float WidthTolerance)
{
    /// <summary>
    /// 深度、宽度的上限（mm，含）。原版面板把这两个值夹在包围盒三边之和 ÷ 2 以内（<c>render_slider_double_input</c>，GLGizmoAdvancedCut.cpp
    /// 3443–3456），内核没有上限；这里是 Worker 边界上的检查：值再大，七刀里有的平面离模型太远，float 网格在那一刀的坐标系里来回变换就走样
    /// （深度 1e8、只留上半时整块模型变形后被当作上半留下）。取 1e4（主会话 2026-12-23）：上限处实测的残余约 0.0003 mm（20 mm 立方体、
    /// 只留上半：深度 1e4 时 20.0003 × 20 × 19.99996）；只有三边之和超过 20 m 的对象上，这个上限才低于面板的范围。切平面矩阵各数的上限
    /// （<c>CutModelEdit</c> 的 <c>MaximumMatrixMagnitude</c>，1e6）是另一条。
    /// </summary>
    public const float MaximumLength = 1e4f;

    /// <summary>
    /// 原版 <c>GLGizmoAdvancedCut::has_valid_groove_shape</c>（GLGizmoAdvancedCut.cpp 2364–2374）：深度、宽度大于 0，|sin(翼偏角)| &gt; 0.01。
    /// 另要求六个数有限、两个容差不小于 0（原版面板的范围是 0～2）、深度与宽度不超过 <see cref="MaximumLength"/>。
    /// </summary>
    public bool IsValid =>
        float.IsFinite(Depth) && float.IsFinite(Width) && float.IsFinite(FlapsAngle) && float.IsFinite(Angle) && float.IsFinite(DepthTolerance) && float.IsFinite(WidthTolerance)
        && Depth > 0f && Width > 0f && Depth <= MaximumLength && Width <= MaximumLength
        && MathF.Abs(MathF.Sin(FlapsAngle)) > 0.01f && DepthTolerance >= 0f && WidthTolerance >= 0f;
}

/// <summary>
/// cut-model：平面切割一个对象，保留上半 / 下半，可切面落床。只建候选，不发布。行为照原版（Lix CutUtils.cpp <c>Cut::perform_with_plane</c> 等）。
/// 涂色照原版 KeepPaint：切前存各部件的涂色与网格（切割空间），切后按几何重投到各结果部件（Lix <c>remap_painting</c>）。
/// 带 <see cref="CutModelRequest.Groove"/> 时照 Bambu Studio 2.9.2.62 <c>Cut::perform_with_groove</c>（D-CUT-002 第 7 节）。
/// </summary>
public static class CutModelEdit
{
    public const string ShapeMessage = "cut-model requires one object/instance, a rigid world cut plane, side/place flags and ownedPath.";
    public const string PathMessage = "cut-model requires a new absolute owned .3mf path.";
    public const string OwnedMessage = "Cut output cannot replace an existing file or a protected input.";

    /// <summary>给了 <c>groove</c> 而它不合格时的应答文本（模型模式与工程模式共用）。</summary>
    public const string GrooveMessage =
        "The groove needs six finite numbers: depth and width above zero and not above 10000, a flap angle whose sine is above 0.01, tolerances not below zero; it cannot be combined with cutToParts.";

    private const int MaximumCutBytes = 32768;
    private const double MaximumMatrixMagnitude = 1e6;

    private static readonly string[] Fields = ["object", "instance", "planeTransform", "keepUpper", "keepLower", "placeUpperOnCut", "placeLowerOnCut", "ownedPath"];

    private static readonly string[] CutFields = ["planeTransform", "keepUpper", "keepLower", "placeUpperOnCut", "placeLowerOnCut"];

    /// <summary>可选的布尔字段；缺省为假。</summary>
    private static readonly string[] OptionalFields = ["flipUpper", "flipLower", "cutToParts", "separateHalves"];

    /// <summary>可选的凹槽对象（燕尾榫）；缺省为平面切割。</summary>
    private const string GrooveField = "groove";

    private static readonly string[] GrooveFields = ["depth", "width", "flapsAngle", "angle", "depthTolerance", "widthTolerance"];

    /// <summary>载荷检查（同 RC2 <c>ModelCutProtocol.ValidModel</c>）；返回 null 时 <paramref name="error"/> 为应答文本。</summary>
    public static CutModelRequest? Parse(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        if (!ExactFields(payload, Fields) || Encoding.UTF8.GetByteCount(payload.GetRawText()) > MaximumCutBytes
            || !Index(payload, "object", out int o) || !Index(payload, "instance", out int i)
            || payload.GetProperty("ownedPath") is not { ValueKind: JsonValueKind.String } p
            || !Flag(payload, "keepUpper", out bool upper) || !Flag(payload, "keepLower", out bool lower)
            || !Flag(payload, "placeUpperOnCut", out bool placeUpper) || !Flag(payload, "placeLowerOnCut", out bool placeLower)
            || !Options(payload, out (bool FlipUpper, bool FlipLower, bool Parts, bool Separate) options)
            || !(upper || lower) || !PartsConsistent(options, upper, lower, placeUpper, placeLower)
            || RigidMatrix(payload.GetProperty("planeTransform")) is not { } plane)
        {
            return null;
        }

        if (!Groove(payload, options.Parts, out CutGroove? groove))
        {
            error = GrooveMessage;
            return null;
        }

        string? path = p.GetString();
        error = PathMessage;
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32768 || path.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(path)
            || !string.Equals(Path.GetExtension(path), ".3mf", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = e.Message;
            return null;
        }

        error = OwnedMessage;
        if (File.Exists(full) || Directory.Exists(full) || !Directory.Exists(Path.GetDirectoryName(full)))
        {
            return null;
        }

        error = null;
        return new CutModelRequest(o, i, plane, upper, lower, placeUpper, placeLower, full, options.FlipUpper, options.FlipLower, options.Parts, options.Separate, groove);
    }

    /// <summary>在 <paramref name="current"/> 上应用请求；错误码与文本照原版（InvalidArgument / Unsupported / ImportFailed / IoError）。</summary>
    public static SessionOutcome Apply(DocumentState current, CutModelRequest r) => Apply(current, r, null, CancellationToken.None);

    /// <summary>
    /// 同上，带进度与取消：<paramref name="progress"/> 收 0～100 的百分比（只增）；<paramref name="cancel"/> 在逐零件、燕尾榫每一刀的检查点上查，
    /// 取消时抛 <see cref="OperationCanceledException"/>，<paramref name="current"/> 不变（状态不可变）。
    /// </summary>
    public static SessionOutcome Apply(DocumentState current, CutModelRequest r, Action<int>? progress, CancellationToken cancel) =>
        Apply(current, r, progress, cancel, out _);

    /// <summary>同上；成功时 <paramref name="added"/> 是切出的对象在结果状态里的下标（次序同结果：上半、下半），不成功时为空。</summary>
    public static SessionOutcome Apply(DocumentState current, CutModelRequest r, Action<int>? progress, CancellationToken cancel, out IReadOnlyList<int> added)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(r);
        added = [];
        if (r.ObjectIndex >= current.Objects.Length || r.InstanceIndex >= current.Objects[r.ObjectIndex].Instances.Length)
        {
            return SessionOutcome.Fail("InvalidArgument", "Cut target outside the model");
        }

        if (Unsupported(current, r) is SessionOutcome refused)
        {
            return refused;
        }

        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        if (InstanceTransformEdit.IsLocked(current, layout, InstanceTransformEdit.Membership(current.Objects, layout)[r.ObjectIndex][r.InstanceIndex]))
        {
            return SessionOutcome.Fail("InvalidArgument", "Objects on a locked plate cannot be selected or edited.");
        }

        SessionOutcome built = Build(current, r, out List<int> pieces, progress, cancel);
        if (!built.Succeeded)
        {
            return built;
        }

        ImmutableArray<DocumentObject> objects = built.State!.Objects;
        int?[][] after = InstanceTransformEdit.Membership(objects, layout);
        foreach (int o in pieces)
        {
            foreach (int? plate in after[o])
            {
                if (InstanceTransformEdit.IsLocked(current, layout, plate))
                {
                    return SessionOutcome.Fail("InvalidArgument", "Cut result would edit a locked plate");
                }
            }
        }

        added = pieces;
        return built;
    }

    /// <summary>
    /// 工程模式的切割参数（<c>project-cut</c> 的 <c>cut</c>）：恰为五个键、≤ 32768 字节、四个布尔、至少留一侧、刚体平面。
    /// 目标下标由调用方按实体 ID 查出；不合时返回 null。
    /// </summary>
    public static CutModelRequest? ParseCut(JsonElement cut, int objectIndex, int instanceIndex) => ParseCut(cut, objectIndex, instanceIndex, out _);

    /// <summary>同上；只因 <c>groove</c> 不合格而返回 null 时 <paramref name="error"/> 为 <see cref="GrooveMessage"/>，其余为 null（调用方用各自的原文）。</summary>
    public static CutModelRequest? ParseCut(JsonElement cut, int objectIndex, int instanceIndex, out string? error)
    {
        error = null;
        if (!ExactFields(cut, CutFields) || Encoding.UTF8.GetByteCount(cut.GetRawText()) > MaximumCutBytes
            || !Flag(cut, "keepUpper", out bool upper) || !Flag(cut, "keepLower", out bool lower)
            || !Flag(cut, "placeUpperOnCut", out bool placeUpper) || !Flag(cut, "placeLowerOnCut", out bool placeLower)
            || !Options(cut, out (bool FlipUpper, bool FlipLower, bool Parts, bool Separate) options)
            || !(upper || lower) || !PartsConsistent(options, upper, lower, placeUpper, placeLower)
            || RigidMatrix(cut.GetProperty("planeTransform")) is not { } plane)
        {
            return null;
        }

        if (!Groove(cut, options.Parts, out CutGroove? groove))
        {
            error = GrooveMessage;
            return null;
        }

        return new CutModelRequest(objectIndex, instanceIndex, plane, upper, lower, placeUpper, placeLower, string.Empty,
            options.FlipUpper, options.FlipLower, options.Parts, options.Separate, groove);
    }

    /// <summary>原版 <c>bridge_cut_unsupported</c> 的前提检查（模型模式与工程模式共用）；通过时 null。</summary>
    internal static SessionOutcome? Precheck(DocumentState s, CutModelRequest r) => Unsupported(s, r);

    /// <summary>
    /// 原版 <c>bridge_cut_candidate</c>（模型模式与工程模式共用）：成功时为切后的状态（源对象删去，块追加在末尾，ID 从会话计数续分），
    /// <paramref name="added"/> 为新对象的下标；切不成时 ImportFailed。
    /// </summary>
    internal static SessionOutcome Build(DocumentState current, CutModelRequest r, out List<int> added) => Build(current, r, out added, null, CancellationToken.None);

    /// <summary>同上，带进度与取消（见 <see cref="Apply(DocumentState, CutModelRequest, Action{int}, CancellationToken)"/>）。</summary>
    internal static SessionOutcome Build(DocumentState current, CutModelRequest r, out List<int> added, Action<int>? progress, CancellationToken cancel)
    {
        // 载荷检查（Parse / ParseCut）已经拦过；直接构造的请求在这里再拦一次。
        if (r.Groove is { } groove && (!groove.IsValid || r.CutToParts))
        {
            added = [];
            return SessionOutcome.Fail("InvalidArgument", GrooveMessage);
        }

        ImmutableArray<DocumentObject> objects;
        ulong next = current.NextId;

        // 进度只增（各刀、各零件依次报）。
        int reported = -1;
        void Report(int percent)
        {
            percent = Math.Clamp(percent, 0, 100);
            if (percent > reported)
            {
                reported = percent;
                progress?.Invoke(percent);
            }
        }

        try
        {
            (objects, added) = Candidate(current.Objects, r, ref next, Report, cancel);
        }
        catch (InvalidOperationException e)
        {
            added = [];
            return SessionOutcome.Fail("ImportFailed", e.Message);
        }

        return SessionOutcome.Ok(current with { Objects = objects, NextId = next });
    }

    // ---------------------------------------------------------------- 前提

    private static SessionOutcome? Unsupported(DocumentState s, CutModelRequest r)
    {
        DocumentObject o = s.Objects[r.ObjectIndex];
        if (DecalGuards.RefuseStructural(o) is { } decals)
        {
            return decals; // 有贴花的对象不切割、不做几何工具
        }

        if (o.Instances.Length != 1)
        {
            return Refuse("Cut currently requires an object with exactly one instance");
        }

        bool cutInfo = CutInfo.Of(s, o, out bool unreadable) is not null;
        bool ranges = !unreadable && LayerRangesEdit.HasRanges(s, o, out unreadable); // 会话的高度范围；未解析的对象照旧看源包
        if (unreadable)
        {
            return SessionOutcome.Fail("IoError", "The source 3MF changed or cannot be read.");
        }

        if (cutInfo)
        {
            return Refuse("Cutting objects with existing connectors or cut relationships is not supported");
        }

        if (ranges || !o.LayerHeightProfile.IsDefaultOrEmpty)
        {
            return Refuse("Cutting objects with height-range settings or variable layer heights is not supported");
        }


        return null;
    }

    private static SessionOutcome Refuse(string message) => SessionOutcome.Fail("Unsupported", message);

    private static bool IsPainted(DocumentVolume v)
    {
        if (Any(v.PaintColor))
        {
            return true;
        }

        foreach (KeyValuePair<string, ImmutableArray<string?>> kv in v.OtherPaint)
        {
            if (Any(kv.Value))
            {
                return true;
            }
        }

        return false;

        static bool Any(ImmutableArray<string?> a)
        {
            if (a.IsDefaultOrEmpty)
            {
                return false;
            }

            foreach (string? x in a)
            {
                if (!string.IsNullOrEmpty(x))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>原版 <c>ModelObject::is_cut()</c>（对象摘要的 <c>cut</c>；"替换为 STL""从磁盘重新加载"在切割对象上不可用）：判断见 <see cref="CutInfo.IsCut"/>。</summary>
    public static bool IsCutObject(DocumentState s, DocumentObject o) => CutInfo.IsCut(s, o);

    /// <summary>
    /// 一个对象各部件网格的开边数之和（原版 <c>its_num_open_edges</c>：只被一个面用到的边，逐部件、不分部件类型，见
    /// <see cref="MeshSplit.EdgesUsedOnce"/>）。Bambu Studio 2.9.2.62 切完后对每个新对象的每个部件查这个数，大于 0 时问一次
    /// "Open edges may be caused by the cut tool, do you want to fix it now?"（GLGizmoAdvancedCut.cpp 1447–1459），不因此拒绝切割。
    /// 本库同样保留这样的结果，数目写进切割命令的应答（D-CUT-002 7.6）。
    /// </summary>
    public static int OpenEdges(DocumentObject o)
    {
        ArgumentNullException.ThrowIfNull(o);
        int n = 0;
        foreach (DocumentVolume v in o.Volumes)
        {
            n += OpenEdges(v.Mesh);
        }

        return n;
    }

    /// <summary>一个部件网格的开边数（同上，原版逐部件查的就是这个数）。</summary>
    public static int OpenEdges(DocumentMesh mesh)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        return MeshSplit.EdgesUsedOnce(mesh.Triangles);
    }

    // ---------------------------------------------------------------- 候选

    /// <summary>
    /// 原版 <c>bridge_cut_candidate</c>：平面须穿过实体部件；按 <c>Cut::perform_with_plane</c> 切；逐块检查实体（顶点有限、体积不为零；不查封闭，
    /// 见 <see cref="OpenEdges"/>）；删源对象，块依次追加在末尾，各实例只沿 Z 落床（XY 不动）。
    /// 燕尾榫（<see cref="CutModelRequest.Groove"/>）按 <c>Cut::perform_with_groove</c> 切，不查"平面须穿过实体"：原版由软件一侧的凹槽边线规则把关
    /// （<c>has_valid_groove</c>），平面中心可以在实体外；其余检查相同。
    /// </summary>
    private static (ImmutableArray<DocumentObject>, List<int>) Candidate(
        ImmutableArray<DocumentObject> objects, CutModelRequest r, ref ulong next, Action<int> report, CancellationToken cancel)
    {
        DocumentObject source = objects[r.ObjectIndex];
        DocumentInstance inst = source.Instances[r.InstanceIndex];
        Affine34 plane = FromRowMajor(r.Plane);
        Affine34 planeInverse = RigidInverse(plane);

        double below = double.PositiveInfinity, above = double.NegativeInfinity;
        foreach (DocumentVolume v in source.Volumes)
        {
            if (v.Type != DocumentVolumeType.ModelPart)
            {
                continue;
            }

            Affine34 t = planeInverse.Then(inst.Transform).Then(v.Transform);
            double[] c = v.Mesh.CoordinatesMm;
            for (int k = 0; k + 2 < c.Length; k += 3)
            {
                // 原版顶点为 float，cast<double>() 后再乘。
                double z = t.Apply((float)c[k], (float)c[k + 1], (float)c[k + 2]).Z;
                if (!double.IsFinite(z))
                {
                    throw new InvalidOperationException("Source geometry must be finite");
                }

                below = Math.Min(below, z);
                above = Math.Max(above, z);
            }
        }

        if (r.Groove is null && !(below < -1e-6 && above > 1e-6))
        {
            throw new InvalidOperationException("Cut plane must pass through the model's solid bounds");
        }

        Affine34 local = plane with { A03 = plane.A03 - inst.Transform.A03, A13 = plane.A13 - inst.Transform.A13, A23 = plane.A23 - inst.Transform.A23 };
        List<DocumentObject> pieces = r.Groove is null
            ? PerformWithPlane(source, inst, local, r, ref next, report, cancel)
            : PerformWithGroove(source, inst, local, r.Groove, r, ref next, report, cancel);
        cancel.ThrowIfCancellationRequested();
        if (pieces.Count == 0)
        {
            throw new InvalidOperationException("Cut produced no retained solid");
        }

        if (pieces.Count != (r.CutToParts ? 1 : (r.KeepUpper ? 1 : 0) + (r.KeepLower ? 1 : 0)))
        {
            throw new InvalidOperationException("A requested cut half is empty; move the plane inside the model");
        }

        foreach (DocumentObject piece in pieces)
        {
            bool solid = false;
            foreach (DocumentVolume v in piece.Volumes)
            {
                if (v.Type != DocumentVolumeType.ModelPart || v.Mesh.TriangleCount == 0)
                {
                    continue;
                }

                float[] f = Floats(v.Mesh);
                foreach (float x in f)
                {
                    if (!float.IsFinite(x))
                    {
                        throw new InvalidOperationException("Cut produced nonfinite geometry");
                    }
                }

                double volume6 = 0;
                int[] t = v.Mesh.Triangles;
                for (int k = 0; k + 2 < t.Length; k += 3)
                {
                    int a = t[k] * 3, b = t[k + 1] * 3, c = t[k + 2] * 3;
                    double bx = f[b], by = f[b + 1], bz = f[b + 2], cx = f[c], cy = f[c + 1], cz = f[c + 2];
                    volume6 += (f[a] * ((by * cz) - (bz * cy))) + (f[a + 1] * ((bz * cx) - (bx * cz))) + (f[a + 2] * ((bx * cy) - (by * cx)));
                }

                // 只拒绝空的部件（体积为零或非有限）。封口没合上、留下开边的结果照原版保留（Bambu Studio 2.9.2.62 perform_cut 不查封闭，切完
                // 只问"现在修复吗"，GLGizmoAdvancedCut.cpp 1447–1459）；各结果对象的开边数见 OpenEdges，随应答报出。应答文字沿用旧的那一句。
                if (!double.IsFinite(volume6) || Math.Abs(volume6) <= 1e-9)
                {
                    throw new InvalidOperationException("Cut produced an empty or non-manifold solid; the original model was kept");
                }

                solid = true;
            }

            if (!solid)
            {
                throw new InvalidOperationException("A requested cut half is empty; move the plane inside the model");
            }
        }

        ImmutableArray<DocumentObject>.Builder builder = objects.ToBuilder();
        builder.RemoveAt(r.ObjectIndex);
        var indices = new List<int>();
        foreach (DocumentObject piece in pieces)
        {
            // 切割结果放到床上：只平移 Z，保留盘上 XY。
            ImmutableArray<DocumentInstance>.Builder dropped = piece.Instances.ToBuilder();
            for (int i = 0; i < dropped.Count; i++)
            {
                double z = InstanceMinZ(piece, dropped[i].Transform);
                if (!double.IsFinite(z))
                {
                    throw new InvalidOperationException("Cut produced invalid bounds");
                }

                dropped[i] = dropped[i] with { Transform = dropped[i].Transform with { A23 = dropped[i].Transform.A23 - z } };
            }

            indices.Add(builder.Count);
            builder.Add(piece with { Instances = dropped.MoveToImmutable() });
        }

        return (builder.ToImmutable(), indices);
    }

    /// <summary>
    /// <c>Cut::perform_with_plane</c>（无连接件、无 KeepAsParts）：实体部件变到切平面坐标切开，各半变回实例坐标作新部件（居中）；
    /// 修饰件不切，带上实例线性部分，按与切平面的位置分到上 / 下半；各半重置实例变换（只留平移，切面落床时转到切面朝下），删去与实体包围盒不相交的修饰件。
    /// 结果次序：上半、下半。
    /// </summary>
    private static List<DocumentObject> PerformWithPlane(
        DocumentObject mo, DocumentInstance inst, Affine34 cut, CutModelRequest r, ref ulong next, Action<int> report, CancellationToken cancel)
    {
        Affine34 instanceMatrix = inst.Transform with { A03 = 0, A13 = 0, A23 = 0 };

        // inverse_cut_matrix = R⁻¹ · T(−offset)；切平面为刚体，R⁻¹ = Rᵀ。
        Affine34 rotationInverse = Transpose(cut with { A03 = 0, A13 = 0, A23 = 0 });
        Affine34 inverseCut = InverseCut(cut);

        // 进度按零件的三角形数分配（至少 1），逐零件查取消〔Bambu CutUtils.cpp 466–499〕；切占 0～90，涂色重投占其余。
        long total = 0, done = 0;
        foreach (DocumentVolume volume in mo.Volumes)
        {
            total += Math.Max(1, volume.Mesh.TriangleCount);
        }

        var upper = new List<DocumentVolume>();
        var lower = new List<DocumentVolume>();
        var saved = new List<SavedPainting>();
        foreach (DocumentVolume volume in mo.Volumes)
        {
            cancel.ThrowIfCancellationRequested();
            if (SavePainting(volume, instanceMatrix) is { } painting)
            {
                saved.Add(painting);
            }

            if (volume.Type != DocumentVolumeType.ModelPart)
            {
                ModifierCut(volume, instanceMatrix, inverseCut, r, upper, lower, ref next);
            }
            else if (volume.Mesh.TriangleCount != 0)
            {
                SolidPartCut(volume, instanceMatrix, inverseCut, cut, r, upper, lower, ref next);
            }

            done += Math.Max(1, volume.Mesh.TriangleCount);
            report((int)(done * CutShare / total));
        }

        var result = new List<DocumentObject>();
        if (r.CutToParts)
        {
            if (upper.Count > 0)
            {
                result.Add(Finish(mo, inst, upper, Affine34.Identity, 0, ref next, deleteModifiers: false));
            }
        }
        else
        {
            // reset_instance_transformation：旋转 = (flip ? Rx(π) : I) · (place_on_cut ? R⁻¹ : I)；上半 flip = FlipUpper，下半 flip =
            // PlaceOnCutLower || FlipLower。
            Affine34 placeUpper = Rotation(r.FlipUpper, r.PlaceUpperOnCut, rotationInverse);
            Affine34 placeLower = Rotation(r.PlaceLowerOnCut || r.FlipLower, r.PlaceLowerOnCut, rotationInverse);

            // separateHalves（Bambu 的两半输出）：两半都在时上半沿源实例的 X 让开 1.1 倍自身宽度，对象名加 _A / _B。不带时同 Lix（不让开、不改名）。
            bool split = r.SeparateHalves && r.KeepUpper && r.KeepLower;
            if (r.KeepUpper && upper.Count > 0)
            {
                result.Add(Finish(mo, inst, upper, placeUpper, split ? 1.1 : 0, ref next, suffix: split ? "_A" : ""));
            }

            if (r.KeepLower && lower.Count > 0)
            {
                result.Add(Finish(mo, inst, lower, placeLower, 0, ref next, suffix: split ? "_B" : ""));
            }
        }

        RestoreAll(result, saved, cancel);
        report(100);
        return result;
    }

    /// <summary>切割本身占进度的份额（百分比）；其余给涂色重投与收尾。</summary>
    private const int CutShare = 90;

    /// <summary>inverse_cut_matrix = R⁻¹ · T(−offset)；切平面为刚体，R⁻¹ = Rᵀ〔Bambu CutUtils.cpp 110、464〕。</summary>
    private static Affine34 InverseCut(Affine34 cut) =>
        Transpose(cut with { A03 = 0, A13 = 0, A23 = 0 }).Then(Affine34.Identity with { A03 = -cut.A03, A13 = -cut.A13, A23 = -cut.A23 });

    /// <summary>Cut::finalize：每份存下的涂色依次叠到每个结果对象的每个模型部件上（keep_existing_paint）。逐份查取消。</summary>
    private static void RestoreAll(List<DocumentObject> result, List<SavedPainting> saved, CancellationToken cancel)
    {
        foreach (SavedPainting painting in saved)
        {
            for (int i = 0; i < result.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                ImmutableArray<DocumentVolume>.Builder vb = result[i].Volumes.ToBuilder();
                for (int k = 0; k < vb.Count; k++)
                {
                    if (vb[k].Type == DocumentVolumeType.ModelPart)
                    {
                        vb[k] = RestorePainting(vb[k], painting);
                    }
                }

                result[i] = result[i] with { Volumes = vb.MoveToImmutable() };
            }
        }
    }

    // ---------------------------------------------------------------- 燕尾榫

    /// <summary>
    /// 燕尾榫的中间块：居中后的网格与它的平移（<c>add_volume(mesh)</c> 的居中量），以及它出自源对象的第几个部件
    /// （<c>cut_info.source_part_idx</c>，Bambu CutUtils.cpp 815–816）。
    /// </summary>
    private sealed record GroovePiece(DocumentMesh Mesh, Affine34 Transform, int SourcePart);

    /// <summary>燕尾榫连切的刀数〔Bambu CutUtils.cpp 833 <c>GrooveCutCount</c>〕。</summary>
    private const int GrooveCutCount = 7;

    /// <summary>
    /// <c>Cut::perform_with_groove(groove, rotation_m, keep_as_parts = false)</c>〔Bambu Studio 2.9.2.62 CutUtils.cpp 788–978〕，逐步翻译：
    /// 上半、下半总是都算出来；工作件（源对象的模型零件）连切七刀，每刀都是一次"切割为零件"式的平面切割（两块都留，C 841–857），
    /// 各块按刀分到上半 / 下半 / 留在工作件里；然后两半各自重置实例、分配修饰件、后处理（让开、落床、翻转）、把同一源零件的各块并成一个零件。
    /// <paramref name="cut"/> 是去掉实例平移的切平面矩阵（<c>m_cut_matrix</c>），它的旋转部分即 <c>rotation_m</c>。结果次序：上半、下半（只含保留且非空的）。
    /// </summary>
    private static List<DocumentObject> PerformWithGroove(
        DocumentObject mo, DocumentInstance inst, Affine34 cut, CutGroove groove, CutModelRequest r, ref ulong next, Action<int> report, CancellationToken cancel)
    {
        Affine34 instanceMatrix = inst.Transform with { A03 = 0, A13 = 0, A23 = 0 };
        Affine34 rotation = cut with { A03 = 0, A13 = 0, A23 = 0 };
        Affine34 rotationInverse = Transpose(rotation);

        // 涂色：切前存一次（同平面切割；原版燕尾榫是逐刀带过去，见 D-CUT-002 7.4 第 7 条）。
        var saved = new List<SavedPainting>();
        var work = new List<GroovePiece>();
        for (int i = 0; i < mo.Volumes.Length; i++)
        {
            DocumentVolume volume = mo.Volumes[i];
            if (SavePainting(volume, instanceMatrix) is { } painting)
            {
                saved.Add(painting);
            }

            // tmp_object：修饰件在第一刀之后就不在了（add_volumes_from_cut 只取模型零件，C 818–828），空网格的模型零件不切（C 492）。
            if (volume.Type == DocumentVolumeType.ModelPart && volume.Mesh.TriangleCount != 0)
            {
                work.Add(new GroovePiece(volume.Mesh, volume.Transform, i));
            }
        }

        // translation_transform(rotation_m * v) * m_cut_matrix，v = (x, 0, z)。
        Affine34 At(double x, double z)
        {
            (double dx, double dy, double dz) = rotation.Apply(x, 0, z);
            return cut with { A03 = cut.A03 + dx, A13 = cut.A13 + dy, A23 = cut.A23 + dz };
        }

        int index = 0;

        // 一刀（C 841–857）：Cut cut(object, m_instance, cut_matrix) 的默认属性是 KeepUpper | KeepLower | CutToParts，两块都出来；
        // 第一刀带源实例的线性部分，其后实例已重置（reset_instance_transformation(object, m_instance)，C 855），为单位阵。
        (List<GroovePiece> Upper, List<GroovePiece> Lower) Step(Affine34 matrix)
        {
            Affine34 instance = index == 0 ? instanceMatrix : Affine34.Identity;
            Affine34 inverse = InverseCut(matrix);
            long total = 0, done = 0;
            foreach (GroovePiece piece in work)
            {
                total += Math.Max(1, piece.Mesh.TriangleCount);
            }

            var up = new List<GroovePiece>();
            var low = new List<GroovePiece>();
            foreach (GroovePiece piece in work)
            {
                cancel.ThrowIfCancellationRequested();
                (CutMesh? upperMesh, CutMesh? lowerMesh) = CutAtZero(piece.Mesh, inverse.Then(instance).Then(piece.Transform));
                if (upperMesh is { Triangles.Length: > 0 })
                {
                    (DocumentMesh mesh, Affine34 transform) = Centred(upperMesh, matrix);
                    up.Add(new GroovePiece(mesh, transform, piece.SourcePart));
                }

                if (lowerMesh is { Triangles.Length: > 0 })
                {
                    (DocumentMesh mesh, Affine34 transform) = Centred(lowerMesh, matrix);
                    low.Add(new GroovePiece(mesh, transform, piece.SourcePart));
                }

                done += Math.Max(1, piece.Mesh.TriangleCount);
                report((int)(((index * total) + done) * CutShare / (GrooveCutCount * total)));
            }

            // 七刀各占 1/7（C 830–839）；工作件已空时这一刀也照样记完。
            index++;
            cancel.ThrowIfCancellationRequested();
            report(index * CutShare / GrooveCutCount);
            return (up, low);
        }

        // 不改变工作件的一刀：只记进度、查取消。
        void Skip()
        {
            index++;
            cancel.ThrowIfCancellationRequested();
            report(index * CutShare / GrooveCutCount);
        }

        var upperPieces = new List<GroovePiece>();
        var lowerPieces = new List<GroovePiece>();
        double halfDepth = 0.5 * (double)groove.Depth; // C 802

        // 上平面（C 861–866）：上面的块归上半，其余留在工作件里。
        (List<GroovePiece> up, List<GroovePiece> low) = Step(At(0, halfDepth));
        upperPieces.AddRange(up);
        work = low;

        // 下平面（C 870–875）：下面的块归下半，工作件只剩中间一层。
        (up, low) = Step(At(0, -halfDepth));
        lowerPieces.AddRange(low);
        work = up;

        // C 879：0.5 * double(groove.width + groove.depth / tan(groove.flaps_angle))；参数是 float，MSVC 取 float 的 tan，括号里按 float 算。
        double sideShift = 0.5 * (double)(groove.Width + (groove.Depth / MathF.Tan(groove.FlapsAngle)));

        // rotation_transform(Vec3d(0, ∓flaps_angle, ∓angle)) = Rz(∓angle) · Ry(∓flaps_angle)。
        Affine34 flank1 = RotationZY(-(double)groove.Angle, -(double)groove.FlapsAngle);
        Affine34 flank2 = RotationZY(groove.Angle, groove.FlapsAngle);

        // 翼面 1（C 882–889）：法向一侧的块归下半。
        (up, low) = Step(At(-sideShift, 0).Then(flank1));
        lowerPieces.AddRange(up);
        work = low;

        // 翼面 2（C 892–899）：法向一侧的块归下半；此时工作件是榫头。
        (up, low) = Step(At(sideShift, 0).Then(flank2));
        lowerPieces.AddRange(up);
        work = low;

        // 容差（C 902–920）：下平面抬高深度容差、留上面；两个翼面各向内移半个宽度容差。
        // 容差为 0 时这一刀与前面的某一刀是同一个平面（下平面、翼面 1、翼面 2），榫头整个在要留的一侧，这一刀不改变它。
        // 本库的 MeshCut 译自 Lix 的 cut_mesh，切面与已有的面重合时封不上口；所以这种刀不切，工作件原样留下（D-CUT-002 7.4 第 10 条）。
        double shiftTolerance = halfDepth - (double)groove.DepthTolerance;
        if (shiftTolerance == halfDepth)
        {
            Skip();
        }
        else
        {
            (up, _) = Step(At(0, -shiftTolerance));
            work = up;
        }

        double sideTolerance = sideShift - (0.5 * (double)groove.WidthTolerance);
        if (sideTolerance == sideShift)
        {
            Skip();
            Skip();
        }
        else
        {
            (_, low) = Step(At(-sideTolerance, 0).Then(flank1));
            work = low;

            // 最后一刀工作件留的是法向一侧的薄片（丢弃）；另一侧是榫头，归上半（C 916–926）。
            (_, low) = Step(At(sideTolerance, 0).Then(flank2));
            work = low;
        }

        upperPieces.AddRange(work);

        // 名字：上半、下半总是都建，所以总是加 _A / _B（C 798–801）；让开见 GrooveHalf。两样都跟 separateHalves 走（不带时不改名、不让开）。
        var result = new List<DocumentObject>();
        if (GrooveHalf(mo, inst, upperPieces, r.KeepUpper, Rotation(r.FlipUpper, r.PlaceUpperOnCut, rotationInverse), r.SeparateHalves, true, ref next) is { } upper)
        {
            result.Add(upper);
        }

        if (GrooveHalf(mo, inst, lowerPieces, r.KeepLower, Rotation(r.PlaceLowerOnCut || r.FlipLower, r.PlaceLowerOnCut, rotationInverse), r.SeparateHalves, false, ref next)
            is { } lower)
        {
            result.Add(lower);
        }

        RestoreAll(result, saved, cancel);
        report(100);
        return result;
    }

    /// <summary>
    /// 燕尾榫的一半（C 952–971）：<c>reset_instance_transformation(half, m_instance, m_cut_matrix)</c> 把实例重置为只留平移；
    /// <c>distribute_modifiers_from_object</c> 把与这一半实体相交的修饰件带过来；<c>post_process</c> 对保留且非空的一半
    /// 让开（上半）、设旋转；<c>merge_solid_parts_inside_object</c> 把同一源零件的各块并成一个零件。不保留或为空时返回 null。
    /// </summary>
    private static DocumentObject? GrooveHalf(
        DocumentObject mo, DocumentInstance inst, List<GroovePiece> pieces, bool keep, Affine34 rotation, bool separate, bool isUpper, ref ulong next)
    {
        // post_process：keep && !object->volumes.empty()（C 402）。没有实体块的一半这里不留（修饰件单独不成对象，见 Candidate 的检查）。
        if (!keep || pieces.Count == 0)
        {
            return null;
        }

        Affine34 offsetOnly = Affine34.Identity with { A03 = inst.Transform.A03, A13 = inst.Transform.A13, A23 = inst.Transform.A23 };
        Affine34 instanceMatrix = inst.Transform with { A03 = 0, A13 = 0, A23 = 0 };

        // distribute_modifiers_from_object（C 555–578）：这一半的包围盒 = 各实体块在（只留平移的）实例下的包围盒并集；修饰件的包围盒在源实例的完整
        // 矩阵下；相交（BoundingBox3Base::intersects，各轴严格不等）就带过来，变换 = 实例线性部分 · 部件矩阵。
        (double, double, double, double, double, double)? solid = null;
        foreach (GroovePiece piece in pieces)
        {
            solid = Union(solid, Box(piece.Mesh, offsetOnly.Then(piece.Transform)));
        }

        var modifiers = new List<DocumentVolume>();
        foreach (DocumentVolume volume in mo.Volumes)
        {
            if (volume.Type != DocumentVolumeType.ModelPart && solid is { } box && IntersectsStrictly(box, Box(volume.Mesh, inst.Transform.Then(volume.Transform))))
            {
                modifiers.Add(volume with { Transform = instanceMatrix.Then(volume.Transform) });
            }
        }

        // post_process → reset_instance_transformation(is_set_offset = set_offset_for_two_part, offset_pos_dir = is_upper)（C 334–340、403）：
        // 上半沿 X 平移 float(全部部件网格包围盒并集的 X 宽 × 1.1)。上半、下半总是都建（discard_half_cut 为假），所以只留上半时也平移；
        // 此时实例旋转已清零，方向是世界 X。包围盒取网格本身（未乘部件矩阵），含刚带过来的修饰件。
        Affine34 it = rotation with { A03 = inst.Transform.A03, A13 = inst.Transform.A13, A23 = inst.Transform.A23 };
        if (separate && isUpper)
        {
            (double, double, double, double, double, double)? raw = null;
            foreach (GroovePiece piece in pieces)
            {
                raw = Union(raw, Box(piece.Mesh, Affine34.Identity));
            }

            foreach (DocumentVolume modifier in modifiers)
            {
                raw = Union(raw, Box(modifier.Mesh, Affine34.Identity));
            }

            if (raw is { } b)
            {
                it = it with { A03 = it.A03 + (float)((b.Item4 - b.Item1) * 1.1) };
            }
        }

        // merge_solid_parts_inside_object(objects, &cut_mo->volumes)（C 587–684）：按源零件分组（首次出现的次序），每组的各块乘各自的部件矩阵后
        // 直接拼接（TriangleMesh::merge，不焊接、不做布尔），add_volume(mesh) 居中；设置取源零件；名字在源对象只有一个模型零件时取这一半对象的名字，
        // 否则取源零件的名字。
        string name = mo.Name + (separate ? (isUpper ? "_A" : "_B") : string.Empty);
        int sourceParts = 0;
        foreach (DocumentVolume volume in mo.Volumes)
        {
            sourceParts += volume.Type == DocumentVolumeType.ModelPart ? 1 : 0;
        }

        var order = new List<int>();
        foreach (GroovePiece piece in pieces)
        {
            if (!order.Contains(piece.SourcePart))
            {
                order.Add(piece.SourcePart);
            }
        }

        var volumes = new List<DocumentVolume>();
        foreach (int source in order)
        {
            var vertices = new List<float>();
            var triangles = new List<int>();
            foreach (GroovePiece piece in pieces)
            {
                if (piece.SourcePart != source)
                {
                    continue;
                }

                int first = vertices.Count / 3;
                vertices.AddRange(Transform(Floats(piece.Mesh), piece.Transform));
                foreach (int t in piece.Mesh.Triangles)
                {
                    triangles.Add(first + t);
                }
            }

            DocumentVolume src = mo.Volumes[source];
            (DocumentMesh centred, double cx, double cy, double cz) = Centre([.. vertices], [.. triangles]);
            volumes.Add(new DocumentVolume(
                next++, sourceParts <= 1 ? name : src.Name, DocumentVolumeType.ModelPart, centred, Affine34.Identity with { A03 = cx, A13 = cy, A23 = cz }, src.Config, [])
            {
                Exact = src.Exact,
                SourceCleared = true,
            });
        }

        // 合并出的零件排在前面，修饰件在后；sort_volumes(true) 按类型稳定排序（Model.cpp 1599–1613；OrderBy 是稳定排序）。
        foreach (DocumentVolume modifier in modifiers.OrderBy(v => (int)v.Type))
        {
            volumes.Add(modifier with { Id = next++ });
        }

        return HalfObject(mo, inst, it, volumes, name, ref next);
    }

    /// <summary>存下的涂色：切割空间的网格与四个通道的细分数据（次序同 <see cref="PaintTarget"/>）。</summary>
    private sealed record SavedPainting(float[] Vertices, int[] Triangles, TriangleSplittingData?[] Data);

    private static readonly PaintTarget[] Targets = [PaintTarget.Color, PaintTarget.Support, PaintTarget.Seam, PaintTarget.FuzzySkin];

    /// <summary><c>ModelVolume::save_painting</c>：有涂色的非空模型部件，网格乘 实例线性部分 · 部件矩阵（左手系时翻转三角形）。</summary>
    private static SavedPainting? SavePainting(DocumentVolume volume, Affine34 instanceMatrix)
    {
        if (volume.Type != DocumentVolumeType.ModelPart || volume.Mesh.TriangleCount == 0 || !IsPainted(volume))
        {
            return null;
        }

        var data = new TriangleSplittingData?[Targets.Length];
        for (int i = 0; i < Targets.Length; i++)
        {
            data[i] = PaintRender.Data(PaintEdit.Strings(volume, Targets[i]));
        }

        Affine34 m = instanceMatrix.Then(volume.Transform);
        int[] t = (int[])volume.Mesh.Triangles.Clone();
        if (Determinant(m) < 0)
        {
            for (int k = 0; k + 2 < t.Length; k += 3)
            {
                (t[k], t[k + 1]) = (t[k + 1], t[k]);
            }
        }

        return new SavedPainting(Transform(Floats(volume.Mesh), m), t, data);
    }

    /// <summary>
    /// <c>ModelVolume::restore_painting(saved, true)</c>：各通道把存下的涂色按几何重投到部件网格上，与部件已有的涂色合并；
    /// 部件网格乘平移（居中量）回到切割空间。重投结果为空时该通道不变。
    /// </summary>
    private static DocumentVolume RestorePainting(DocumentVolume volume, SavedPainting saved)
    {
        float[]? vertices = null;
        for (int i = 0; i < Targets.Length; i++)
        {
            if (saved.Data[i] is not { } source)
            {
                continue;
            }

            vertices ??= Floats(volume.Mesh);
            TriangleSplittingData remapped = TriangleSelector.RemapPainting(
                saved.Vertices, saved.Triangles, source, vertices, volume.Mesh.Triangles,
                Affine34.Identity with { A03 = volume.Transform.A03, A13 = volume.Transform.A13, A23 = volume.Transform.A23 },
                PaintRender.Data(PaintEdit.Strings(volume, Targets[i])));
            if (remapped.Bitstream.Count > 0)
            {
                volume = PaintEdit.WithStrings(volume, Targets[i], PaintStroke.ToStrings(remapped, volume.Mesh.TriangleCount));
            }
        }

        return volume;
    }

    /// <summary>
    /// <c>process_volume_cut</c> + <c>process_solid_part_cut</c>：网格（float）乘 inverse_cut · 实例线性部分 · 部件矩阵，左手系时翻转三角形；
    /// 在 z = 0 处切（封口）；各半乘回切平面矩阵，作新部件（名、设置照源部件），居中。
    /// </summary>
    private static void SolidPartCut(
        DocumentVolume volume, Affine34 instanceMatrix, Affine34 inverseCut, Affine34 cut, CutModelRequest r,
        List<DocumentVolume> upper, List<DocumentVolume> lower, ref ulong next)
    {
        (CutMesh? up, CutMesh? low) = CutAtZero(volume.Mesh, inverseCut.Then(instanceMatrix).Then(volume.Transform));
        if (r.CutToParts)
        {
            if (up is { Triangles.Length: > 0 })
            {
                upper.Add(CutVolume(up, volume, cut, ref next, "_A"));
            }

            if (low is { Triangles.Length: > 0 })
            {
                upper.Add(CutVolume(low, volume, cut, ref next, "_B"));
            }

            return;
        }

        if (r.KeepUpper && up is { Triangles.Length: > 0 })
        {
            upper.Add(CutVolume(up, volume, cut, ref next));
        }

        if (r.KeepLower && low is { Triangles.Length: > 0 })
        {
            lower.Add(CutVolume(low, volume, cut, ref next));
        }
    }

    /// <summary><c>add_cut_volume</c>：网格乘切平面矩阵（float 存），<c>add_volume(mesh)</c> 居中（部件变换原为单位阵，平移 = 居中量）。</summary>
    private static DocumentVolume CutVolume(CutMesh mesh, DocumentVolume src, Affine34 cut, ref ulong next, string suffix = "")
    {
        (DocumentMesh centred, Affine34 t) = Centred(mesh, cut);
        return new DocumentVolume(next++, src.Name + suffix, DocumentVolumeType.ModelPart, centred, t, src.Config, [])
        {
            Exact = src.Exact,
            SourceCleared = true,
        };
    }

    /// <summary>
    /// <c>process_volume_cut</c> 的几何部分：网格（float）乘 <paramref name="m"/>（inverse_cut · 实例线性部分 · 部件矩阵），左手系时翻转三角形，
    /// 在 z = 0 处切开并封口；两个输出都要（cut_mesh 的 upper、lower 指针均非空）。
    /// </summary>
    private static (CutMesh? Upper, CutMesh? Lower) CutAtZero(DocumentMesh mesh, Affine34 m)
    {
        float[] v = Transform(Floats(mesh), m);
        int[] t = (int[])mesh.Triangles.Clone();
        if (Determinant(m) < 0)
        {
            for (int k = 0; k + 2 < t.Length; k += 3)
            {
                (t[k], t[k + 1]) = (t[k + 1], t[k]);
            }
        }

        return MeshCut.Cut(v, t, 0f, triangulateCaps: true);
    }

    /// <summary><c>add_cut_volume</c> 的几何部分：网格乘切平面矩阵（float 存），居中；返回居中后的网格与部件变换（平移 = 居中量）。</summary>
    private static (DocumentMesh Mesh, Affine34 Transform) Centred(CutMesh mesh, Affine34 cut)
    {
        float[] v = Transform(mesh.Vertices, cut);
        (DocumentMesh centred, double cx, double cy, double cz) = Centre(v, mesh.Triangles);
        return (centred, Affine34.Identity with { A03 = cx, A13 = cy, A23 = cz });
    }

    /// <summary>
    /// <c>process_modifier_cut</c>：修饰件不切，变换改为 实例线性部分 · 部件矩阵；
    /// 在切平面坐标下包围盒 min z ≥ 0 或跨过平面进上半，max z ≤ 0 或跨过平面进下半。
    /// </summary>
    private static void ModifierCut(
        DocumentVolume volume, Affine34 instanceMatrix, Affine34 inverseCut, CutModelRequest r,
        List<DocumentVolume> upper, List<DocumentVolume> lower, ref ulong next)
    {
        Affine34 matrix = instanceMatrix.Then(volume.Transform);
        if (r.CutToParts)
        {
            upper.Add(volume with { Id = next++, Transform = matrix }); // CutToParts：修饰件全进上半对象
            return;
        }

        (double minZ, double maxZ) = ZRange(volume.Mesh, inverseCut.Then(matrix));
        bool crossed = minZ <= 0 && maxZ >= 0;
        if (r.KeepUpper && (minZ >= 0 || crossed))
        {
            upper.Add(volume with { Id = next++, Transform = matrix });
        }

        if (r.KeepLower && (maxZ <= 0 || crossed))
        {
            lower.Add(volume with { Id = next++, Transform = matrix });
        }
    }

    /// <summary>
    /// <c>clone_for_cut</c> + <c>post_process</c>：对象名、设置照源对象；实例重置为 平移 + <paramref name="rotation"/>
    /// （源实例不保留 Z 旋转与缩放；原版经欧拉角往返，这里直接用旋转矩阵，差在末位）；再删去与实体包围盒不相交的修饰件
    /// （<c>delete_extra_modifiers</c>，各轴严格不等，贴着不算相交）。
    /// </summary>
    private static DocumentObject Finish(
        DocumentObject mo, DocumentInstance inst, List<DocumentVolume> volumes, Affine34 rotation, double separate, ref ulong next, bool deleteModifiers = true, string suffix = "")
    {
        Affine34 it = rotation with { A03 = inst.Transform.A03, A13 = inst.Transform.A13, A23 = inst.Transform.A23 };
        if (separate > 0)
        {
            // reset_instance_transformation(is_set_offset)：部件网格（未乘部件矩阵）包围盒的 X 宽 × 1.1，沿源实例去缩放（左手系先乘 scale(-1, 1, 1)）后的 X 轴平移。
            (double, double, double, double, double, double)? raw = null;
            foreach (DocumentVolume v in volumes)
            {
                raw = Union(raw, Box(v.Mesh, Affine34.Identity));
            }

            if (raw is { } b)
            {
                Affine34 l = inst.Transform;
                double nx = Math.Sqrt((l.A00 * l.A00) + (l.A10 * l.A10) + (l.A20 * l.A20));
                double sign = Determinant(l) < 0 ? -1 : 1;
                double d = (b.Item4 - b.Item1) * separate * sign / (nx > 0 ? nx : 1);
                it = it with { A03 = it.A03 + (l.A00 * d), A13 = it.A13 + (l.A10 * d), A23 = it.A23 + (l.A20 * d) };
            }
        }

        var kept = new List<DocumentVolume>(volumes);
        (double, double, double, double, double, double)? box = null;
        foreach (DocumentVolume v in kept)
        {
            if (v.Type == DocumentVolumeType.ModelPart)
            {
                box = Union(box, Box(v.Mesh, it.Then(v.Transform)));
            }
        }

        for (int i = kept.Count - 1; i >= 0; i--)
        {
            if (deleteModifiers && kept[i].Type != DocumentVolumeType.ModelPart && (box is not { } b || !IntersectsStrictly(b, Box(kept[i].Mesh, it.Then(kept[i].Transform)))))
            {
                kept.RemoveAt(i);
            }
        }

        return HalfObject(mo, inst, it, kept, mo.Name + suffix, ref next);
    }

    /// <summary><c>clone_for_cut</c> 出来的结果对象：设置照源对象，无可变层高，一个实例（<paramref name="it"/>），不再指向源包里的对象。</summary>
    private static DocumentObject HalfObject(DocumentObject mo, DocumentInstance inst, Affine34 it, List<DocumentVolume> volumes, string name, ref ulong next) =>
        mo with
        {
            Id = next++,
            Name = name,
            LayerHeightProfile = [],
            Volumes = [.. volumes],
            Instances = [new DocumentInstance(next, it, inst.Printable, inst.AutoDrop) { LoadedId = next++ }],
            SourceObject = 0,
        };

    /// <summary><c>get_instance_min_z</c>：世界 z 最小值 = 实体部件顶点（float）乘 实例线性部分 · 部件矩阵 的最小 z（原版用凸包，顶点子集，最小值相同）。</summary>
    private static double InstanceMinZ(DocumentObject o, Affine34 instance)
    {
        Affine34 mi = instance with { A03 = 0, A13 = 0, A23 = 0 };
        double min = double.MaxValue;
        foreach (DocumentVolume v in o.Volumes)
        {
            if (v.Type == DocumentVolumeType.ModelPart)
            {
                min = Math.Min(min, ZRange(v.Mesh, mi.Then(v.Transform)).Min);
            }
        }

        // 没有实体部件时按 0（原版 min_z == DBL_MAX 时置 0），再加实例 Z 平移。
        return (min == double.MaxValue ? 0 : min) + instance.A23;
    }

    // ---- 网格与矩阵 ----

    private static float[] Floats(DocumentMesh m)
    {
        double[] c = m.CoordinatesMm;
        var f = new float[c.Length];
        for (int i = 0; i < c.Length; i++)
        {
            f[i] = (float)c[i];
        }

        return f;
    }

    /// <summary><c>its_transform</c>：v = (T · v.cast&lt;double&gt;()).cast&lt;float&gt;()。</summary>
    private static float[] Transform(float[] v, Affine34 m)
    {
        var o = new float[v.Length];
        for (int i = 0; i + 2 < v.Length; i += 3)
        {
            (double x, double y, double z) = m.Apply(v[i], v[i + 1], v[i + 2]);
            o[i] = (float)x;
            o[i + 1] = (float)y;
            o[i + 2] = (float)z;
        }

        return o;
    }

    /// <summary><c>center_geometry_after_creation</c>：包围盒中心（float 顶点）不为零时网格平移 −(float)中心，返回中心作部件平移。</summary>
    private static (DocumentMesh Mesh, double X, double Y, double Z) Centre(float[] v, int[] t)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        for (int i = 0; i + 2 < v.Length; i += 3)
        {
            minX = Math.Min(minX, v[i]);
            minY = Math.Min(minY, v[i + 1]);
            minZ = Math.Min(minZ, v[i + 2]);
            maxX = Math.Max(maxX, v[i]);
            maxY = Math.Max(maxY, v[i + 1]);
            maxZ = Math.Max(maxZ, v[i + 2]);
        }

        double cx = (minX + maxX) / 2, cy = (minY + maxY) / 2, cz = (minZ + maxZ) / 2;
        bool shift = cx != 0 || cy != 0 || cz != 0;
        float fx = -(float)cx, fy = -(float)cy, fz = -(float)cz;
        var coords = new double[v.Length];
        for (int i = 0; i + 2 < v.Length; i += 3)
        {
            coords[i] = shift ? v[i] + fx : v[i];
            coords[i + 1] = shift ? v[i + 1] + fy : v[i + 1];
            coords[i + 2] = shift ? v[i + 2] + fz : v[i + 2];
        }

        return shift ? (new DocumentMesh(coords, t), cx, cy, cz) : (new DocumentMesh(coords, t), 0, 0, 0);
    }

    private static (double Min, double Max) ZRange(DocumentMesh mesh, Affine34 m)
    {
        double min = double.MaxValue, max = double.MinValue;
        double[] c = mesh.CoordinatesMm;
        for (int k = 0; k + 2 < c.Length; k += 3)
        {
            double z = m.Apply((float)c[k], (float)c[k + 1], (float)c[k + 2]).Z;
            min = Math.Min(min, z);
            max = Math.Max(max, z);
        }

        return (min, max);
    }

    private static (double, double, double, double, double, double) Box(DocumentMesh mesh, Affine34 m)
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
        double[] c = mesh.CoordinatesMm;
        for (int k = 0; k + 2 < c.Length; k += 3)
        {
            (double x, double y, double z) = m.Apply((float)c[k], (float)c[k + 1], (float)c[k + 2]);
            (x0, y0, z0) = (Math.Min(x0, x), Math.Min(y0, y), Math.Min(z0, z));
            (x1, y1, z1) = (Math.Max(x1, x), Math.Max(y1, y), Math.Max(z1, z));
        }

        return (x0, y0, z0, x1, y1, z1);
    }

    private static (double, double, double, double, double, double) Union(
        (double, double, double, double, double, double)? a, (double X0, double Y0, double Z0, double X1, double Y1, double Z1) b) =>
        a is not { } p ? b : (Math.Min(p.Item1, b.X0), Math.Min(p.Item2, b.Y0), Math.Min(p.Item3, b.Z0), Math.Max(p.Item4, b.X1), Math.Max(p.Item5, b.Y1), Math.Max(p.Item6, b.Z1));

    /// <summary>
    /// <c>BoundingBox3Base::intersects</c> 的原文〔Bambu BoundingBox.hpp 158–160〕：各轴严格不等（贴着不算相交）。平面切割删多余的修饰件
    /// （<c>delete_extra_modifiers</c>，CutUtils.cpp 515–526）与燕尾榫分配修饰件（<c>distribute_modifiers_from_object</c>，555–578）都用它。
    /// </summary>
    private static bool IntersectsStrictly(
        (double X0, double Y0, double Z0, double X1, double Y1, double Z1) a, (double X0, double Y0, double Z0, double X1, double Y1, double Z1) b) =>
        a.X0 < b.X1 && a.X1 > b.X0 && a.Y0 < b.Y1 && a.Y1 > b.Y0 && a.Z0 < b.Z1 && a.Z1 > b.Z0;

    /// <summary><c>rotation_transform(Vec3d(0, y, z))</c> = Rz(z) · Ry(y)〔Bambu Geometry.cpp <c>rotation_transform</c>：Rz · Ry · Rx〕。</summary>
    private static Affine34 RotationZY(double z, double y)
    {
        double cz = Math.Cos(z), sz = Math.Sin(z), cy = Math.Cos(y), sy = Math.Sin(y);
        return new Affine34(cz * cy, -sz, cz * sy, 0, sz * cy, cz, sz * sy, 0, -sy, 0, cy, 0);
    }

    private static Affine34 FromRowMajor(ImmutableArray<double> m) =>
        new(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11]);

    private static Affine34 Transpose(Affine34 m) => new(m.A00, m.A10, m.A20, 0, m.A01, m.A11, m.A21, 0, m.A02, m.A12, m.A22, 0);

    private static Affine34 RigidInverse(Affine34 m)
    {
        Affine34 rt = Transpose(m);
        (double x, double y, double z) = rt.Apply(m.A03, m.A13, m.A23);
        return rt with { A03 = -x, A13 = -y, A23 = -z };
    }

    /// <summary>(flip ? Rx(π) : I) · (place ? R⁻¹ : I)〔Bambu CutUtils.cpp 349–357〕。</summary>
    private static Affine34 Rotation(bool flip, bool place, Affine34 rotationInverse) =>
        (flip ? RotationXPi() : Affine34.Identity).Then(place ? rotationInverse : Affine34.Identity);

    private static Affine34 RotationXPi() => new(1, 0, 0, 0, 0, Math.Cos(Math.PI), -Math.Sin(Math.PI), 0, 0, Math.Sin(Math.PI), Math.Cos(Math.PI), 0);

    private static double Determinant(Affine34 m) =>
        (m.A00 * ((m.A11 * m.A22) - (m.A12 * m.A21))) - (m.A01 * ((m.A10 * m.A22) - (m.A12 * m.A20))) + (m.A02 * ((m.A10 * m.A21) - (m.A11 * m.A20)));

    // ---------------------------------------------------------------- 载荷

    /// <summary>
    /// RC2 <c>ModelCutProtocol.ValidMatrix(rigid: true)</c>：16 个有限数、绝对值 ≤ 1e6、末行 0 0 0 1、行列式 1（±1e-6）、RᵀR 与 I 近似（同 Eigen isApprox 1e-6）。
    /// </summary>
    private static ImmutableArray<double>? RigidMatrix(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 16)
        {
            return null;
        }

        var m = new double[16];
        int i = 0;
        foreach (JsonElement item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out double n) || !double.IsFinite(n) || Math.Abs(n) > MaximumMatrixMagnitude)
            {
                return null;
            }

            m[i++] = n;
        }

        const double epsilon = 1e-6;
        if (m[12] != 0 || m[13] != 0 || m[14] != 0 || m[15] != 1)
        {
            return null;
        }

        double det = (m[0] * ((m[5] * m[10]) - (m[6] * m[9]))) - (m[1] * ((m[4] * m[10]) - (m[6] * m[8]))) + (m[2] * ((m[4] * m[9]) - (m[5] * m[8])));
        if (!double.IsFinite(det) || Math.Abs(det) <= 1e-12 || Math.Abs(det - 1) > epsilon)
        {
            return null;
        }

        double difference = 0, norm = 0;
        for (int a = 0; a < 3; a++)
        {
            for (int b = 0; b < 3; b++)
            {
                double dot = (m[a] * m[b]) + (m[4 + a] * m[4 + b]) + (m[8 + a] * m[8 + b]);
                double delta = dot - (a == b ? 1 : 0);
                difference += delta * delta;
                norm += dot * dot;
            }
        }

        return difference > epsilon * epsilon * Math.Min(norm, 3) ? null : [.. m];
    }

    private static bool Flag(JsonElement value, string key, out bool b)
    {
        JsonElement e = value.GetProperty(key);
        b = e.ValueKind == JsonValueKind.True;
        return e.ValueKind is JsonValueKind.True or JsonValueKind.False;
    }

    /// <summary>四个可选布尔（缺省假）；给了而不是布尔时不合格。</summary>
    private static bool Options(JsonElement value, out (bool FlipUpper, bool FlipLower, bool Parts, bool Separate) options)
    {
        var v = new bool[OptionalFields.Length];
        for (int k = 0; k < OptionalFields.Length; k++)
        {
            if (value.TryGetProperty(OptionalFields[k], out _) && !Flag(value, OptionalFields[k], out v[k]))
            {
                options = default;
                return false;
            }
        }

        options = (v[0], v[1], v[2], v[3]);
        return true;
    }

    /// <summary>"切割为零件"时两半都留、不落床、不翻转、不让开（Bambu 勾上时强制 keep 两半、清掉 place / rotate；后处理只重置实例变换）。</summary>
    private static bool PartsConsistent((bool FlipUpper, bool FlipLower, bool Parts, bool Separate) o, bool upper, bool lower, bool placeUpper, bool placeLower) =>
        !o.Parts || (upper && lower && !placeUpper && !placeLower && !o.FlipUpper && !o.FlipLower && !o.Separate);

    /// <summary>
    /// 可选的 <c>groove</c>：没有时为 null（平面切割）。给了时须是恰好六个数的对象，换成 float（原版 <c>struct Groove</c> 存 float）后合格
    /// （<see cref="CutGroove.IsValid"/>），且不与 cutToParts 同用；否则返回假。
    /// </summary>
    private static bool Groove(JsonElement value, bool parts, out CutGroove? groove)
    {
        groove = null;
        if (!value.TryGetProperty(GrooveField, out JsonElement g))
        {
            return true;
        }

        if (parts || !ExactFields(g, GrooveFields, options: false))
        {
            return false;
        }

        var n = new float[GrooveFields.Length];
        for (int k = 0; k < GrooveFields.Length; k++)
        {
            JsonElement e = g.GetProperty(GrooveFields[k]);
            if (e.ValueKind != JsonValueKind.Number || !e.TryGetDouble(out double d) || !double.IsFinite(d))
            {
                return false;
            }

            n[k] = (float)d;
        }

        var parsed = new CutGroove(n[0], n[1], n[2], n[3], n[4], n[5]);
        if (!parsed.IsValid)
        {
            return false;
        }

        groove = parsed;
        return true;
    }

    private static bool Index(JsonElement value, string key, out int n) =>
        (n = 0) == 0 && value.GetProperty(key).ValueKind == JsonValueKind.Number && value.GetProperty(key).TryGetInt32(out n) && n >= 0;

    /// <summary><paramref name="fields"/> 都在、没有别的名字；<paramref name="options"/> 为真时另许可选的布尔字段与 <c>groove</c>。</summary>
    private static bool ExactFields(JsonElement value, string[] fields, bool options = true)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var seen = new SortedSet<string>(StringComparer.Ordinal);
        int optional = 0;
        foreach (JsonProperty p in value.EnumerateObject())
        {
            bool known = Array.IndexOf(fields, p.Name) >= 0;
            bool optionalName = options && (Array.IndexOf(OptionalFields, p.Name) >= 0 || string.Equals(p.Name, GrooveField, StringComparison.Ordinal));
            if ((!known && !optionalName) || !seen.Add(p.Name))
            {
                return false;
            }

            optional += known ? 0 : 1;
        }

        return seen.Count - optional == fields.Length;
    }
}
