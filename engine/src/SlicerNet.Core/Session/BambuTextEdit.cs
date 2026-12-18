using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Text;

namespace SlicerNet.Core.Session;

/// <summary>文字的参数（应用面板的值）。长度单位 mm，角度为度。</summary>
public sealed record BambuTextParams
{
    public required string Text { get; init; }

    public required string FontPath { get; init; }

    public int FontIndex { get; init; }

    public string FontName { get; init; } = string.Empty;

    public ImmutableArray<(string Path, int Index)> FallbackFonts { get; init; } = [];

    public float Size { get; init; } = 10f;

    public bool Bold { get; init; }

    public bool Italic { get; init; }

    /// <summary>null：加粗时取 ascent/4，否则不加粗〔Bambu GLGizmoText.cpp:1140–1170〕。</summary>
    public float? Boldness { get; init; }

    /// <summary>null：倾斜时取 0.2，否则不倾斜。</summary>
    public float? Skew { get; init; }

    public float TextGap { get; init; }

    public float LineGapMm { get; init; }

    public HorizontalAlignName Align { get; init; } = HorizontalAlignName.Center;

    public float Thickness { get; init; } = 2f;

    public float EmbeddedDepth { get; init; }

    public float Angle { get; init; }

    public BambuTextType SurfaceType { get; init; } = BambuTextType.Surface;

    public DocumentVolumeType VolumeType { get; init; } = DocumentVolumeType.ModelPart;
}

/// <summary>视图里的命中：命中零件在对象中的下标、世界坐标的点与单位法向（已朝向相机）。</summary>
public sealed record BambuTextHit(int Volume, double X, double Y, double Z, double NX, double NY, double NZ);

/// <summary>text-edit 的请求。<see cref="VolumeIndex"/> 只用于改。</summary>
public sealed record BambuTextEditRequest(bool Create, int ObjectIndex, int InstanceIndex, int VolumeIndex, BambuTextParams Text, BambuTextHit? Hit, string OwnedPath)
{
    /// <summary>op "attach"：只含一个零件、还不是文字的对象（刚追加的 <c>text-model</c> 文件）挂上文字信息并重新生成。</summary>
    public bool Attach { get; init; }
}

/// <summary>
/// Bambu Studio 2.9.2.62 文字工具的引擎侧（D-TXT-002）：新建、改文字零件（网格见 <see cref="BambuTextGeometry"/>），读回文字零件，写只含文字的对象，读字体度量。
/// 文字信息以 <c>&lt;text_info/&gt;</c> 元素原文存在零件的浮雕透传里，写出同 Bambu〔Bambu bbs_3mf.cpp:8611–8667〕。
/// </summary>
public static class BambuTextEdit
{
    public const string Command = "text-edit";

    public const string ProjectCommand = "project-text-edit";

    public const string ListCommand = "text-list";

    public const string ProjectListCommand = "project-text-list";

    public const string ModelCommand = "text-model";

    public const string FontInfoCommand = "text-font-info";

    public const string ShapeMessage =
        "text-edit takes {op:\"create\"|\"update\"|\"attach\", object, instance, volume (update, attach), text, hit?, ownedPath}.";

    public const string ProjectShapeMessage =
        "project-text-edit takes edit {op:\"create\"|\"update\", objectId, instanceId, volumeId (update), text, hit?}.";

    public const string TextMessage = "Invalid text parameters.";

    public const string OutsideMessage = "Text target outside model";

    public const string NotTextMessage = "The selected part is not a text part";

    public const string LastSolidPartMessage = "You can't change a type of the last solid part of the object.";

    /// <summary>Bambu 的默认样式名（K4）。</summary>
    public const string DefaultStyleName = "Recommend";

    /// <summary>Bambu 新建文字零件的名字〔Bambu EmbossJob.cpp:220〕。</summary>
    public const string VolumeName = "text_shape";

    private const int MaxTextBytes = 4096;

    private const int MaxPayloadBytes = 65536;

    private static readonly string[] ModelFields = ["op", "object", "instance", "volume", "text", "hit", "ownedPath"];

    private static readonly string[] ProjectFields = ["op", "objectId", "instanceId", "volumeId", "text", "hit"];

    private static readonly string[] TextFields =
    [
        "text", "fontPath", "fontIndex", "fontName", "fallbackFonts", "size", "bold", "italic", "boldness", "skew", "textGap", "lineGapMm", "align", "thickness",
        "embeddedDepth", "angle", "surfaceType", "volumeType",
    ];

    // ---------------------------------------------------------------- 载荷

    /// <summary>模型模式载荷。</summary>
    public static BambuTextEditRequest? Parse(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        if (payload.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(payload.GetRawText()) > MaxPayloadBytes || !Fields(payload, ModelFields))
        {
            return null;
        }

        if (!Op(payload, out bool create, out bool attach) || !Index(payload, "object", out int o) || !Index(payload, "instance", out int i))
        {
            return null;
        }

        int v = -1;
        if (!create && !Index(payload, "volume", out v))
        {
            return null;
        }

        if (create && payload.TryGetProperty("volume", out _))
        {
            return null;
        }

        if (!payload.TryGetProperty("ownedPath", out JsonElement owned) || owned.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string path = owned.GetString()!;
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32768 || path.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(path)
            || InstanceTransformEdit.CheckOwnedPath(path, out string? full) is not null)
        {
            error = "text-edit requires a new absolute owned .3mf path.";
            return null;
        }

        if (ParseText(payload, out error) is not { } text)
        {
            return null;
        }

        if (!ParseHit(payload, out BambuTextHit? hit))
        {
            error = ShapeMessage;
            return null;
        }

        error = null;
        return new BambuTextEditRequest(create, o, i, v, text, hit, full!) { Attach = attach };
    }

    /// <summary><c>text</c> 字段。</summary>
    public static BambuTextParams? ParseText(JsonElement holder, out string? error)
    {
        error = TextMessage;
        if (!holder.TryGetProperty("text", out JsonElement t) || t.ValueKind != JsonValueKind.Object || !Fields(t, TextFields, required: ["text", "fontPath", "size", "thickness"]))
        {
            return null;
        }

        string text = t.GetProperty("text").ValueKind == JsonValueKind.String ? t.GetProperty("text").GetString()! : string.Empty;
        if (text.Trim(' ', '\n', '\t', '\r').Length == 0 || Encoding.UTF8.GetByteCount(text) > MaxTextBytes || text.Contains('\0', StringComparison.Ordinal))
        {
            return null;
        }

        if (t.GetProperty("fontPath") is not { ValueKind: JsonValueKind.String } fp || fp.GetString() is not { Length: > 0 and <= 4096 } fontPath
            || !Path.IsPathFullyQualified(fontPath) || fontPath.Contains('\0', StringComparison.Ordinal))
        {
            return null;
        }

        var fallbacks = ImmutableArray.CreateBuilder<(string, int)>();
        if (t.TryGetProperty("fallbackFonts", out JsonElement fb) && fb.ValueKind != JsonValueKind.Null)
        {
            if (fb.ValueKind != JsonValueKind.Array || fb.GetArrayLength() > 8)
            {
                return null;
            }

            foreach (JsonElement f in fb.EnumerateArray())
            {
                if (f.ValueKind != JsonValueKind.Object || !f.TryGetProperty("path", out JsonElement p) || p.ValueKind != JsonValueKind.String
                    || p.GetString() is not { Length: > 0 and <= 4096 } fpath || !Path.IsPathFullyQualified(fpath))
                {
                    return null;
                }

                int idx = 0;
                if (f.TryGetProperty("index", out JsonElement fi) && (fi.ValueKind != JsonValueKind.Number || !fi.TryGetInt32(out idx) || idx < 0))
                {
                    return null;
                }

                fallbacks.Add((fpath, idx));
            }
        }

        if (!Num(t, "size", 1, 10000, 10, out double size) || !Num(t, "thickness", 0.1, 10000, 2, out double thickness)
            || !Num(t, "embeddedDepth", 0, 10000, 0, out double embed) || !Num(t, "textGap", -20, 200, 0, out double gap)
            || !Num(t, "lineGapMm", -10000, 10000, 0, out double lineGap) || !Num(t, "angle", -180, 180, 0, out double angle)
            || !OptNum(t, "boldness", -5e5, 5e5, out double? boldness) || !OptNum(t, "skew", -100, 100, out double? skew)
            || !Int(t, "fontIndex", 0, 1000, 0, out int fontIndex) || !Int(t, "surfaceType", 0, 3, 1, out int surfaceType)
            || !Int(t, "volumeType", 0, 2, 0, out int volumeType) || !Bool(t, "bold", out bool bold) || !Bool(t, "italic", out bool italic))
        {
            return null;
        }

        string fontName = string.Empty;
        if (t.TryGetProperty("fontName", out JsonElement fn))
        {
            if (fn.ValueKind != JsonValueKind.String || fn.GetString()!.Length > 256)
            {
                return null;
            }

            fontName = fn.GetString()!;
        }

        HorizontalAlignName align = HorizontalAlignName.Center;
        if (t.TryGetProperty("align", out JsonElement al))
        {
            if (al.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            switch (al.GetString())
            {
                case "left":
                    align = HorizontalAlignName.Left;
                    break;
                case "right":
                    align = HorizontalAlignName.Right;
                    break;
                case "center":
                    break;
                default:
                    return null;
            }
        }

        error = null;
        return new BambuTextParams
        {
            Text = text,
            FontPath = fontPath,
            FontIndex = fontIndex,
            FontName = fontName,
            FallbackFonts = fallbacks.ToImmutable(),
            Size = (float)size,
            Bold = bold,
            Italic = italic,
            Boldness = boldness is double b ? (float)b : null,
            Skew = skew is double s ? (float)s : null,
            TextGap = (float)gap,
            LineGapMm = (float)lineGap,
            Align = align,
            Thickness = (float)thickness,
            EmbeddedDepth = (float)embed,
            Angle = (float)angle,
            SurfaceType = (BambuTextType)surfaceType,
            VolumeType = (DocumentVolumeType)volumeType,
        };
    }

    private static bool ParseHit(JsonElement holder, out BambuTextHit? hit)
    {
        hit = null;
        if (!holder.TryGetProperty("hit", out JsonElement h) || h.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (h.ValueKind != JsonValueKind.Object || !Fields(h, ["volume", "position", "normal"]) || !Index(h, "volume", out int v)
            || !Vec(h, "position", out double[] p) || !Vec(h, "normal", out double[] n))
        {
            return false;
        }

        double len = Math.Sqrt((n[0] * n[0]) + (n[1] * n[1]) + (n[2] * n[2]));
        if (!(len > 0.5 && len < 1.5) || p.Any(x => Math.Abs(x) > 1e7))
        {
            return false;
        }

        hit = new BambuTextHit(v, p[0], p[1], p[2], n[0] / len, n[1] / len, n[2] / len);
        return true;
    }

    // ---------------------------------------------------------------- 模型模式

    /// <summary>模型模式：盘锁检查后编辑（<see cref="Build"/>）。</summary>
    public static SessionOutcome Apply(DocumentState current, BambuTextEditRequest request, CancellationToken cancel, out ulong volumeId, out int volumeIndex)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(request);
        volumeId = 0;
        volumeIndex = -1;
        if (request.ObjectIndex < 0 || request.ObjectIndex >= current.Objects.Length)
        {
            return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
        }

        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        DocumentObject obj = current.Objects[request.ObjectIndex];
        foreach (DocumentInstance inst in obj.Instances)
        {
            if (InstanceTransformEdit.IsLocked(current, layout, layout?.PlateOf(obj, inst)))
            {
                return SessionOutcome.Fail("InvalidArgument", InstanceTransformEdit.LockedPlateMessage);
            }
        }

        return Build(current, request, cancel, out volumeId, out volumeIndex);
    }

    // ---------------------------------------------------------------- 工程模式

    /// <summary>工程模式：实体 ID 换成下标后同模型模式；对象任一实例没有唯一成员盘或在锁定盘上时拒绝。</summary>
    public static ProjectGeomOutcome Project(DocumentState state, ProjectFacts facts, JsonElement edit, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", ProjectGeomEdit.Unsupported);
        }

        if (ParseProject(state, edit, out string? error) is not { } request)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", error);
        }

        DocumentObject obj = state.Objects[request.ObjectIndex];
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

        SessionOutcome built = Build(state, request, cancel, out _, out _);
        if (!built.Succeeded || built.State is not { } candidate)
        {
            return ProjectGeomOutcome.Fail(built);
        }

        return ProjectGeomEdit.ValidatePlates(candidate, facts, "ConfigurationInvalid") is { } invalid ? invalid : ProjectGeomOutcome.Ok(candidate);
    }

    private static BambuTextEditRequest? ParseProject(DocumentState state, JsonElement edit, out string? error)
    {
        error = ProjectShapeMessage;
        if (edit.ValueKind != JsonValueKind.Object || !Fields(edit, ProjectFields) || !Op(edit, out bool create, out bool attach) || !UInt(edit, "objectId", out ulong objectId)
            || !UInt(edit, "instanceId", out ulong instanceId))
        {
            return null;
        }

        ulong volumeId = 0;
        if ((!create && !UInt(edit, "volumeId", out volumeId)) || (create && edit.TryGetProperty("volumeId", out _)))
        {
            return null;
        }

        if (ParseText(edit, out error) is not { } text)
        {
            return null;
        }

        if (!ParseHit(edit, out BambuTextHit? hit))
        {
            error = ProjectShapeMessage;
            return null;
        }

        error = ProjectGeomEdit.UnknownIdentity;
        for (int o = 0; o < state.Objects.Length; o++)
        {
            DocumentObject obj = state.Objects[o];
            if (obj.Id != objectId)
            {
                continue;
            }

            int inst = obj.Instances.IndexOf(obj.Instances.FirstOrDefault(x => x.Id == instanceId)!);
            int vol = create ? -1 : obj.Volumes.IndexOf(obj.Volumes.FirstOrDefault(x => x.Id == volumeId)!);
            if (inst < 0 || (!create && vol < 0))
            {
                return null;
            }

            error = null;
            return new BambuTextEditRequest(create, o, inst, vol, text, hit, string.Empty) { Attach = attach };
        }

        return null;
    }

    // ---------------------------------------------------------------- 编辑

    /// <summary>
    /// 新建或改一个文字零件（Bambu GLGizmoText::generate_text_volume + GenerateTextJob）：
    /// <list type="bullet">
    /// <item>新建：有命中时文字坐标系照命中点与法向（<see cref="BambuTextGeometry.TextFrameInWorld"/>）；没有命中时放在实例包围盒前方 2 mm、贴床、"不环绕"〔Bambu GLGizmoText.cpp:1656–1675〕。</item>
    /// <item>改：有命中（拖到新位置）时重算坐标系；改模式时以原点与法向重算；只改角度时绕自身 Z 转差值；否则坐标系不变（零件变换）。</item>
    /// <item>对象只剩这一个实体零件时为独立文字：模式恒为"不环绕"，类型不能改，生成后贴床。</item>
    /// </list>
    /// </summary>
    internal static SessionOutcome Build(DocumentState current, BambuTextEditRequest r, CancellationToken cancel, out ulong volumeId, out int volumeIndex)
    {
        volumeId = 0;
        volumeIndex = -1;
        DocumentObject obj = current.Objects[r.ObjectIndex];
        if (r.InstanceIndex < 0 || r.InstanceIndex >= obj.Instances.Length || (!r.Create && (r.VolumeIndex < 0 || r.VolumeIndex >= obj.Volumes.Length)))
        {
            return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
        }

        if (DecalGuards.HasDecals(obj))
        {
            return SessionOutcome.Fail("InvalidArgument", DecalGuards.StructuralMessage);
        }

        if (r.Hit is { } h && (h.Volume < 0 || h.Volume >= obj.Volumes.Length || (!r.Create && h.Volume == r.VolumeIndex)))
        {
            return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
        }

        DocumentInstance instance = obj.Instances[r.InstanceIndex];
        DocumentVolume? old = r.Create ? null : obj.Volumes[r.VolumeIndex];
        BambuTextInfo? oldInfo = old is null ? null : InfoOf(old);
        // update 只改文字零件；attach 只给只含一个零件、还不是文字的对象挂上文字
        if (!r.Create && (r.Attach ? oldInfo is not null || obj.Volumes.Length != 1 : oldInfo is null))
        {
            return SessionOutcome.Fail("InvalidArgument", NotTextMessage);
        }

        bool standalone = !r.Create && IsOnlyPart(obj, r.VolumeIndex);
        DocumentVolumeType type = standalone ? DocumentVolumeType.ModelPart : r.Text.VolumeType;
        if (!r.Create && old!.Type == DocumentVolumeType.ModelPart && type != DocumentVolumeType.ModelPart && !obj.Volumes.Where((x, k) => k != r.VolumeIndex).Any(x => x.Type == DocumentVolumeType.ModelPart))
        {
            return SessionOutcome.Fail("InvalidArgument", LastSolidPartMessage);
        }

        if (!r.Create && old!.Type > DocumentVolumeType.ParameterModifier)
        {
            return SessionOutcome.Fail("InvalidArgument", VolumeEdit.TextTypeMessage);
        }

        BambuTextType mode = r.Text.SurfaceType;
        int hitMesh = r.Hit?.Volume ?? oldInfo?.HitMesh ?? -1;
        Affine34 instanceTr = instance.Transform;
        Affine34 frameInObject;
        if (r.Hit is { } hit)
        {
            V3 n = new(hit.NX, hit.NY, hit.NZ);
            Affine34 world = BambuTextGeometry.TextFrameInWorld(n, new V3(hit.X, hit.Y, hit.Z), r.Text.Angle, mode);
            frameInObject = ProjectTransform.Inverse(instanceTr).Then(world);
        }
        else if (r.Create)
        {
            hitMesh = -1;
            mode = BambuTextType.Horizontal;
            if (PlateLayout.WorldBounds(obj, instance) is not { } bb)
            {
                return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
            }

            var pos = new V3((bb.MinX + bb.MaxX) / 2, bb.MinY - 2, bb.MinZ + BambuTextGeometry.SafeSurfaceOffset);
            Affine34 world = BambuTextGeometry.TextFrameInWorld(V3.UnitZ, pos, r.Text.Angle, mode);
            frameInObject = ProjectTransform.Inverse(instanceTr).Then(world);
        }
        else
        {
            frameInObject = old!.Transform;
            BambuTextType oldMode = oldInfo?.SurfaceType ?? BambuTextType.Horizontal;
            float oldAngle = oldInfo?.RotateAngle ?? 0f;
            if (!standalone && hitMesh >= 0 && mode != oldMode)
            {
                // switch_text_type：以原点与法向重算；离开"环绕+水平"时法向取所贴零件上离原点最近点的法向〔Bambu GLGizmoText.cpp:3909–3918、3751–3768〕
                Affine34 world = instanceTr.Then(frameInObject);
                V3 origin = BambuTextGeometry.Column(world, 3);
                V3 normal = BambuTextGeometry.Column(world, 2).Normalized();
                if (oldMode == BambuTextType.SurfaceHorizontal && hitMesh < obj.Volumes.Length && ClosestNormal(obj.Volumes[hitMesh], instanceTr, origin) is { } closest)
                {
                    normal = closest;
                }

                frameInObject = ProjectTransform.Inverse(instanceTr).Then(BambuTextGeometry.TextFrameInWorld(normal, origin, r.Text.Angle, mode));
            }
            else if (Math.Abs(r.Text.Angle - oldAngle) > 1e-6)
            {
                // 转角度：绕自身 Z 转差值〔Bambu GLGizmoText.cpp:1317–1336〕
                double a = (r.Text.Angle - oldAngle) * Math.PI / 180.0;
                double s = Math.Sin(a), c = Math.Cos(a);
                frameInObject = frameInObject.Then(new Affine34(c, -s, 0, 0, s, c, 0, 0, 0, 0, 1, 0));
            }
        }

        if (standalone || hitMesh < 0)
        {
            mode = BambuTextType.Horizontal;
        }

        cancel.ThrowIfCancellationRequested();
        if (Fonts(r.Text, out string? fontError) is not { } fonts)
        {
            return SessionOutcome.Fail("InvalidArgument", fontError!);
        }

        FontProp prop = Prop(r.Text, fonts.Main);
        var sources = new List<BambuTextSource>();
        for (int k = 0; k < obj.Volumes.Length; k++)
        {
            DocumentVolume v = obj.Volumes[k];
            if ((!r.Create && k == r.VolumeIndex) || v.Type != DocumentVolumeType.ModelPart || InfoOf(v) is not null)
            {
                continue;
            }

            sources.Add(new BambuTextSource(v.Mesh.CoordinatesMm, v.Mesh.Triangles, v.Transform));
        }

        var request = new BambuTextRequest
        {
            Text = r.Text.Text,
            Font = fonts.Main,
            Fallbacks = fonts.Fallbacks,
            Prop = prop,
            TextGap = r.Text.TextGap,
            Thickness = r.Text.Thickness,
            EmbeddedDepth = r.Text.EmbeddedDepth,
            Type = mode,
            IsOutside = type == DocumentVolumeType.ModelPart,
            TextInObject = frameInObject,
            ObjectInWorld = instanceTr,
            SliceParts = sources,
        };

        EmbossMesh mesh;
        try
        {
            mesh = BambuTextGeometry.Generate(request);
        }
        catch (TextToolsException e)
        {
            return SessionOutcome.Fail("InvalidArgument", e.Message);
        }

        cancel.ThrowIfCancellationRequested();
        BambuTextInfo info = Info(r.Text, prop, mode, hitMesh, oldInfo);
        var docMesh = new DocumentMesh(ToDouble(mesh.Vertices), mesh.Triangles);
        var emboss = new EmbossPassthrough([info.ToXml()], []);
        ulong next = current.NextId;
        var list = obj.Volumes.ToList();
        ImmutableSortedDictionary<string, string> objectConfig = obj.Config;
        DocumentVolume volume;
        if (r.Create)
        {
            // create_text_volume〔Bambu EmbossJob.cpp:205–223〕：耗材取对象的，没有时零件与对象都设 1
            ImmutableSortedDictionary<string, string> config = DocumentState.EmptySettings;
            if (objectConfig.TryGetValue("extruder", out string? extruder))
            {
                config = config.Add("extruder", extruder);
            }
            else
            {
                config = config.Add("extruder", "1");
                objectConfig = objectConfig.SetItem("extruder", "1");
            }

            volume = new DocumentVolume(next++, VolumeName, type, docMesh, frameInObject, config, []) { Emboss = emboss, SourceCleared = true };
            list.Add(volume);
        }
        else
        {
            // recreate_model_volume〔Bambu EmbossJob.cpp:187–203〕：名字、类型（面板可改）、配置照旧
            volume = new DocumentVolume(old!.Id, old.Name, type, docMesh, frameInObject, old.Config, [])
            {
                Emboss = emboss,
                SourceCleared = true,
                PartGuid = old.PartGuid,
            };
            list[r.VolumeIndex] = volume;
        }

        DecalDerivation.SortVolumes(list);
        DocumentObject edited = obj with { Volumes = [.. list], Config = objectConfig };
        if (standalone)
        {
            edited = VolumeReloadEdit.EnsureOnBed(edited);
        }

        volumeId = volume.Id;
        volumeIndex = edited.Volumes.IndexOf(edited.Volumes.First(x => x.Id == volume.Id));
        return SessionOutcome.Ok(current with { Objects = current.Objects.SetItem(r.ObjectIndex, edited), NextId = next });
    }

    /// <summary>对象除 <paramref name="volumeIndex"/> 外没有别的模型零件（Bambu <c>is_the_only_one_part</c>）。</summary>
    private static bool IsOnlyPart(DocumentObject obj, int volumeIndex) =>
        obj.Volumes[volumeIndex].Type == DocumentVolumeType.ModelPart && !obj.Volumes.Where((v, k) => k != volumeIndex).Any(v => v.Type == DocumentVolumeType.ModelPart);

    /// <summary>所贴零件上离 <paramref name="worldPoint"/> 最近的点的法向（世界坐标）。</summary>
    private static V3? ClosestNormal(DocumentVolume v, Affine34 instance, V3 worldPoint)
    {
        Affine34 m = instance.Then(v.Transform);
        double[] c = v.Mesh.CoordinatesMm;
        int[] t = v.Mesh.Triangles;
        double best = double.MaxValue;
        V3? normal = null;
        for (int k = 0; k + 2 < t.Length; k += 3)
        {
            V3 a = P(m, c, t[k]), b = P(m, c, t[k + 1]), d = P(m, c, t[k + 2]);
            V3 q = ClosestOnTriangle(worldPoint, a, b, d);
            double dist = (q - worldPoint).Length;
            if (dist < best)
            {
                best = dist;
                normal = (b - a).Cross(d - a).Normalized();
            }
        }

        return normal;

        static V3 P(Affine34 m, double[] c, int i)
        {
            (double x, double y, double z) = m.Apply(c[3 * i], c[(3 * i) + 1], c[(3 * i) + 2]);
            return new V3(x, y, z);
        }
    }

    private static V3 ClosestOnTriangle(V3 p, V3 a, V3 b, V3 c)
    {
        V3 ab = b - a, ac = c - a, ap = p - a;
        double d1 = ab.Dot(ap), d2 = ac.Dot(ap);
        if (d1 <= 0 && d2 <= 0)
        {
            return a;
        }

        V3 bp = p - b;
        double d3 = ab.Dot(bp), d4 = ac.Dot(bp);
        if (d3 >= 0 && d4 <= d3)
        {
            return b;
        }

        double vc = (d1 * d4) - (d3 * d2);
        if (vc <= 0 && d1 >= 0 && d3 <= 0)
        {
            return a + (d1 / (d1 - d3) * ab);
        }

        V3 cp = p - c;
        double d5 = ab.Dot(cp), d6 = ac.Dot(cp);
        if (d6 >= 0 && d5 <= d6)
        {
            return c;
        }

        double vb = (d5 * d2) - (d1 * d6);
        if (vb <= 0 && d2 >= 0 && d6 <= 0)
        {
            return a + (d2 / (d2 - d6) * ac);
        }

        double va = (d3 * d6) - (d5 * d4);
        if (va <= 0 && (d4 - d3) >= 0 && (d5 - d6) >= 0)
        {
            return b + ((d4 - d3) / ((d4 - d3) + (d5 - d6)) * (c - b));
        }

        double denom = 1 / (va + vb + vc);
        return a + (vb * denom * ab) + (vc * denom * ac);
    }

    private static double[] ToDouble(float[] v)
    {
        var d = new double[v.Length];
        for (int k = 0; k < v.Length; k++)
        {
            d[k] = v[k];
        }

        return d;
    }

    /// <summary>零件的 Bambu 文字信息（浮雕透传里第一个 <c>text_info</c>）；没有时 null。</summary>
    public static BambuTextInfo? InfoOf(DocumentVolume volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        return InfoOf(volume.Emboss);
    }

    /// <summary>
    /// 零件是 Bambu 文字（有文字非空的 <c>text_info</c>）：3MF 读入时网格不居中，零件变换保持为文字坐标系〔Bambu 2.9.2.62 bbs_3mf.cpp:5803–5804
    /// <c>modify_to_center_geometry = is_text ? false : true</c>〕。
    /// </summary>
    internal static bool IsText(EmbossPassthrough? emboss) => InfoOf(emboss) is not null;

    private static BambuTextInfo? InfoOf(EmbossPassthrough? emboss)
    {
        if (emboss is not { } e)
        {
            return null;
        }

        foreach (string element in e.Elements)
        {
            if (element.StartsWith("<" + BambuTextInfo.ElementName, StringComparison.Ordinal) && BambuTextInfo.Parse(element) is { Text.Length: > 0 } info)
            {
                return info;
            }
        }

        return null;
    }

    /// <summary>
    /// 写进 3MF 的文字信息〔Bambu GLGizmoText.cpp:4078–4114 get_text_info〕：命中只写零件号，点与法向为 0（Bambu 只拷 mesh_id）；版本 2.8；字体序号 −1；竖直对齐沿用原值（面板不改）。
    /// </summary>
    private static BambuTextInfo Info(BambuTextParams p, FontProp prop, BambuTextType mode, int hitMesh, BambuTextInfo? old) => new()
    {
        Text = p.Text,
        FontName = p.FontName,
        FontVersion = BambuTextInfo.CurrentFontVersion,
        StyleName = old?.StyleName is { Length: > 0 } style ? style : DefaultStyleName,
        Boldness = prop.Boldness ?? 0f,
        Skew = prop.Skew ?? 0f,
        FontIndex = -1,
        FontSize = p.Size,
        Thickness = p.Thickness,
        EmbeddedDepth = p.EmbeddedDepth,
        RotateAngle = p.Angle,
        TextGap = p.TextGap,
        LineGap = prop.LineGap,
        Horizontal = p.Align,
        Vertical = old?.Vertical ?? VerticalAlignName.Middle,
        Bold = prop.Boldness > 0,
        Italic = prop.Skew > 0,
        SurfaceType = mode,
        HitMesh = hitMesh,
    };

    // ---------------------------------------------------------------- 字体

    private sealed record LoadedFonts(FontFileWithCache Main, List<FontFileWithCache> Fallbacks);

    private static readonly object FontGate = new();
    private static readonly Dictionary<(string Path, long Length, DateTime Write), FontFile?> FontCache = [];

    /// <summary>读一个字体文件（按路径、长度、修改时间缓存）；读不出时 null。</summary>
    private static FontFile? LoadFont(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length > 256L * 1024 * 1024)
            {
                return null;
            }

            var key = (fi.FullName, fi.Length, fi.LastWriteTimeUtc);
            lock (FontGate)
            {
                if (FontCache.TryGetValue(key, out FontFile? cached))
                {
                    return cached;
                }
            }

            FontFile? font = Emboss.CreateFontFile(File.ReadAllBytes(fi.FullName));
            lock (FontGate)
            {
                if (FontCache.Count > 32)
                {
                    FontCache.Clear();
                }

                FontCache[key] = font;
            }

            return font;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static LoadedFonts? Fonts(BambuTextParams p, out string? error)
    {
        TextShape.EnsureHeal();
        error = "Font could not be opened by the text engine";
        if (LoadFont(p.FontPath) is not { } main || p.FontIndex >= main.Infos.Count)
        {
            return null;
        }

        var fallbacks = new List<FontFileWithCache>();
        foreach ((string path, int index) in p.FallbackFonts)
        {
            if (LoadFont(path) is { } f && index < f.Infos.Count)
            {
                // 后备字体用字体集第 0 个（Bambu 用 wxFont 打开，同样只取一个字体）
                fallbacks.Add(new FontFileWithCache(f));
            }
        }

        error = null;
        return new LoadedFonts(new FontFileWithCache(main), fallbacks);
    }

    /// <summary>面板值 → 字体属性：加粗缺省 ascent/4、倾斜缺省 0.2〔Bambu GLGizmoText.cpp:1140–1170〕；行距 mm → 字体单位〔1415–1421〕。</summary>
    private static FontProp Prop(BambuTextParams p, FontFileWithCache font)
    {
        var prop = new FontProp(p.Size) { CollectionNumber = (uint)p.FontIndex, AlignHorizontal = (HorizontalAlign)(int)p.Align };
        FontFile.Info info = Emboss.GetFontInfo(font.FontFile!, prop);
        prop.Boldness = p.Boldness ?? (p.Bold ? info.Ascent / 4f : null);
        prop.Skew = p.Skew ?? (p.Italic ? 0.2f : null);
        int lineGap = p.Size > 0 ? (int)Emboss.RoundHalfAway(p.LineGapMm * info.UnitPerEm / p.Size) : 0;
        prop.LineGap = lineGap == 0 ? null : lineGap;
        return prop;
    }

    /// <summary><c>text-font-info</c>：<c>{fontPath, fontIndex, size}</c> → 字体度量与行高（mm）。</summary>
    public static bool FontInfo(JsonElement payload, out (int Ascent, int Descent, int Linegap, int UnitsPerEm, double LineHeightMm) result, out string? error)
    {
        result = default;
        error = "text-font-info takes {fontPath, fontIndex, size}.";
        if (payload.ValueKind != JsonValueKind.Object || !Fields(payload, ["fontPath", "fontIndex", "size"], required: ["fontPath", "size"])
            || payload.GetProperty("fontPath") is not { ValueKind: JsonValueKind.String } fp || fp.GetString() is not { Length: > 0 } path || !Path.IsPathFullyQualified(path)
            || !Num(payload, "size", 0.001, 10000, 10, out double size) || !Int(payload, "fontIndex", 0, 1000, 0, out int index))
        {
            return false;
        }

        error = "Font could not be opened by the text engine";
        if (LoadFont(path) is not { } font || index >= font.Infos.Count)
        {
            return false;
        }

        FontFile.Info info = font.Infos[index];
        double lineHeight = info.UnitPerEm > 0 ? (double)(info.Ascent - info.Descent + info.Linegap) * size / info.UnitPerEm : 0;
        result = (info.Ascent, info.Descent, info.Linegap, info.UnitPerEm, lineHeight);
        error = null;
        return true;
    }

    // ---------------------------------------------------------------- 独立文字对象

    /// <summary>
    /// <c>text-model</c>：<c>{text, name, output}</c>，把只含文字的对象写成一个核心规范 3MF（同 <c>primitive-model</c>，网格不居中、实例抬到床上），应用再追加；
    /// 追加后应用用 <c>text-edit</c> 的 update 给它挂上文字信息。网格照 Bambu CreateObjectTextJob〔Bambu EmbossJob.cpp:2225–2263〕。
    /// </summary>
    public static string? WriteModel(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !Fields(payload, ["text", "name", "output"]))
        {
            return "text-model takes {text, name, output}.";
        }

        if (ParseText(payload, out string? error) is not { } p)
        {
            return error;
        }

        if (payload.GetProperty("name") is not { ValueKind: JsonValueKind.String } nameValue || nameValue.GetString() is not { } name || name.Trim().Length == 0
            || name.Length > PrimitiveModel.MaxName || name.Any(char.IsControl))
        {
            return "text-model takes {text, name, output}.";
        }

        if (payload.GetProperty("output") is not { ValueKind: JsonValueKind.String } outputValue || outputValue.GetString() is not { } output
            || !Path.IsPathFullyQualified(output) || InstanceTransformEdit.CheckOwnedPath(output, out string? full) is not null)
        {
            return "text-model output must be a new absolute .3mf path in an existing directory.";
        }

        if (Fonts(p, out string? fontError) is not { } fonts)
        {
            return fontError;
        }

        FontProp prop = Prop(p, fonts.Main);
        EmbossMesh mesh;
        try
        {
            mesh = BambuTextGeometry.GenerateStandalone(new BambuTextRequest
            {
                Text = p.Text,
                Font = fonts.Main,
                Fallbacks = fonts.Fallbacks,
                Prop = prop,
                TextGap = p.TextGap,
                Thickness = p.Thickness,
                EmbeddedDepth = p.EmbeddedDepth,
                Type = BambuTextType.Horizontal,
                IsOutside = true,
            });
        }
        catch (TextToolsException e)
        {
            return e.Message;
        }

        var docMesh = new DocumentMesh(ToDouble(mesh.Vertices), mesh.Triangles);
        double minZ = double.PositiveInfinity;
        for (int k = 2; k < docMesh.CoordinatesMm.Length; k += 3)
        {
            minZ = Math.Min(minZ, docMesh.CoordinatesMm[k]);
        }

        PrimitiveModel.WritePackage(PrimitiveModel.ModelXml(docMesh, name, -minZ), full!);
        return null;
    }

    // ---------------------------------------------------------------- 读回

    /// <summary><c>text-list</c> 的 <c>texts</c> 数组：全部带文字信息的零件。</summary>
    public static void WriteTexts(Utf8JsonWriter w, DocumentState state)
    {
        ArgumentNullException.ThrowIfNull(w);
        ArgumentNullException.ThrowIfNull(state);
        w.WriteStartArray("texts");
        for (int o = 0; o < state.Objects.Length; o++)
        {
            DocumentObject obj = state.Objects[o];
            for (int v = 0; v < obj.Volumes.Length; v++)
            {
                if (InfoOf(obj.Volumes[v]) is not { } info)
                {
                    continue;
                }

                DocumentVolume vol = obj.Volumes[v];
                w.WriteStartObject();
                w.WriteNumber("object", o);
                w.WriteNumber("volume", v);
                w.WriteNumber("objectId", obj.Id);
                w.WriteNumber("volumeId", vol.Id);
                w.WriteNumber("type", (int)vol.Type);
                w.WriteBoolean("standalone", IsOnlyPart(obj, v));
                Affine34 t = vol.Transform;
                w.WriteStartArray("transform");
                foreach (double x in new[] { t.A00, t.A01, t.A02, t.A03, t.A10, t.A11, t.A12, t.A13, t.A20, t.A21, t.A22, t.A23 })
                {
                    w.WriteNumberValue(x);
                }

                w.WriteEndArray();
                w.WriteStartObject("info");
                w.WriteString("text", info.Text);
                w.WriteString("fontName", info.FontName);
                w.WriteString("fontVersion", info.FontVersion);
                w.WriteString("styleName", info.StyleName);
                w.WriteNumber("fontSize", info.FontSize);
                w.WriteBoolean("bold", info.Bold);
                w.WriteBoolean("italic", info.Italic);
                WriteOpt(w, "boldness", info.Boldness);
                WriteOpt(w, "skew", info.Skew);
                w.WriteNumber("thickness", info.Thickness);
                w.WriteNumber("embeddedDepth", info.EmbeddedDepth);
                w.WriteNumber("angle", info.RotateAngle);
                w.WriteNumber("textGap", info.TextGap);
                if (info.LineGap is int lg)
                {
                    w.WriteNumber("lineGap", lg);
                }
                else
                {
                    w.WriteNull("lineGap");
                }

                w.WriteString("align", info.Horizontal switch { HorizontalAlignName.Left => "left", HorizontalAlignName.Right => "right", _ => "center" });
                w.WriteString("valign", info.Vertical switch { VerticalAlignName.Top => "top", VerticalAlignName.Bottom => "bottom", _ => "middle" });
                w.WriteNumber("surfaceType", (int)info.SurfaceType);
                w.WriteNumber("hitMesh", info.HitMesh);
                w.WriteStartArray("hitPosition");
                w.WriteNumberValue(info.HitPosition.X);
                w.WriteNumberValue(info.HitPosition.Y);
                w.WriteNumberValue(info.HitPosition.Z);
                w.WriteEndArray();
                w.WriteStartArray("hitNormal");
                w.WriteNumberValue(info.HitNormal.X);
                w.WriteNumberValue(info.HitNormal.Y);
                w.WriteNumberValue(info.HitNormal.Z);
                w.WriteEndArray();
                w.WriteEndObject();
                w.WriteEndObject();
            }
        }

        w.WriteEndArray();
    }

    private static void WriteOpt(Utf8JsonWriter w, string name, float? value)
    {
        if (value is float f)
        {
            w.WriteNumber(name, f);
        }
        else
        {
            w.WriteNull(name);
        }
    }

    // ---------------------------------------------------------------- 小工具

    private static bool Op(JsonElement v, out bool create) => Op(v, out create, out _);

    private static bool Op(JsonElement v, out bool create, out bool attach)
    {
        create = false;
        attach = false;
        if (!v.TryGetProperty("op", out JsonElement op) || op.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        create = op.ValueEquals("create");
        attach = op.ValueEquals("attach");
        return create || attach || op.ValueEquals("update");
    }

    /// <summary>字段只能是 <paramref name="allowed"/> 中的、不重复；<paramref name="required"/> 为空时不查必需。</summary>
    private static bool Fields(JsonElement v, string[] allowed, string[]? required = null)
    {
        if (v.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty p in v.EnumerateObject())
        {
            if (Array.IndexOf(allowed, p.Name) < 0 || !seen.Add(p.Name))
            {
                return false;
            }
        }

        return required is null || required.All(seen.Contains);
    }

    private static bool Index(JsonElement v, string key, out int n)
    {
        n = -1;
        return v.TryGetProperty(key, out JsonElement e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out n) && n >= 0;
    }

    private static bool UInt(JsonElement v, string key, out ulong n)
    {
        n = 0;
        return v.TryGetProperty(key, out JsonElement e) && e.ValueKind == JsonValueKind.Number && e.TryGetUInt64(out n) && n != 0;
    }

    private static bool Num(JsonElement v, string key, double min, double max, double fallback, out double n)
    {
        n = fallback;
        if (!v.TryGetProperty(key, out JsonElement e))
        {
            return true;
        }

        return e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out n) && double.IsFinite(n) && n >= min && n <= max;
    }

    private static bool OptNum(JsonElement v, string key, double min, double max, out double? n)
    {
        n = null;
        if (!v.TryGetProperty(key, out JsonElement e) || e.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (e.ValueKind != JsonValueKind.Number || !e.TryGetDouble(out double d) || !double.IsFinite(d) || d < min || d > max)
        {
            return false;
        }

        n = d;
        return true;
    }

    private static bool Int(JsonElement v, string key, int min, int max, int fallback, out int n)
    {
        n = fallback;
        if (!v.TryGetProperty(key, out JsonElement e))
        {
            return true;
        }

        return e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out n) && n >= min && n <= max;
    }

    private static bool Bool(JsonElement v, string key, out bool b)
    {
        b = false;
        if (!v.TryGetProperty(key, out JsonElement e))
        {
            return true;
        }

        if (e.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }

        b = e.GetBoolean();
        return true;
    }

    private static bool Vec(JsonElement v, string key, out double[] p)
    {
        p = [];
        if (!v.TryGetProperty(key, out JsonElement e) || e.ValueKind != JsonValueKind.Array || e.GetArrayLength() != 3)
        {
            return false;
        }

        var r = new double[3];
        int k = 0;
        foreach (JsonElement x in e.EnumerateArray())
        {
            if (x.ValueKind != JsonValueKind.Number || !x.TryGetDouble(out r[k]) || !double.IsFinite(r[k]))
            {
                return false;
            }

            k++;
        }

        p = r;
        return true;
    }
}
