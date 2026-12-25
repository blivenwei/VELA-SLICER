using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Text;

namespace SlicerNet.Core.Session;

/// <summary>decal-edit 的操作。</summary>
public enum DecalEditOp
{
    Create,
    Update,
    Delete,

    /// <summary>旧文字零件换成贴花。</summary>
    Convert,
}

/// <summary>
/// decal-edit 的请求。<see cref="DecalId"/> 为贴花会话 ID（update / delete 必填）；<see cref="ObjectIndex"/> 为对象下标（可选，给出时须与贴花所在对象一致；
/// create 时须缺省，独立对象新建自己的对象）。<see cref="Source"/>、<see cref="Groups"/>、<see cref="Params"/> 为 create / update 的新内容（已编译）。
/// </summary>
public sealed record DecalEditRequest(
    DecalEditOp Op, int? ObjectIndex, ulong? DecalId, DecalSource? Source, ImmutableArray<DecalGroup> Groups, ImmutableSortedDictionary<string, string> Params, string OwnedPath)
{
    /// <summary>放置（已规整）：create 时 null 即独立对象；update 时 null 即保留原放置。</summary>
    public DecalPlacement? Placement { get; init; }

    /// <summary>
    /// update 不带 <c>source</c>：沿用贴花已存的来源与编译轮廓；此时 <see cref="Source"/> 为 null，<see cref="Groups"/> 为占位（多边形空），
    /// 由 <see cref="DecalEdit.Apply"/> 按旧贴花填轮廓。
    /// </summary>
    public bool KeepSource { get; init; }

    /// <summary>convert 的目标零件（volume_id）。</summary>
    public ulong? PartId { get; init; }

    /// <summary>convert 用的字体文件（绝对路径）。</summary>
    public string? FontPath { get; init; }

    /// <summary>新建独立对象的实例中心（世界 XY）；null 时取活动盘中心。工程模式由 <c>project-decal-edit</c> 给目标盘的中心。</summary>
    public (double X, double Y)? Centre { get; init; }
}

/// <summary>
/// decal-edit（本库新增命令）：新建、改、删贴花，把旧文字零件换成贴花。编译（字体 → 轮廓）在这里做，结果写进贴花；派生也在这里做：每个操作返回之前自己刷新
/// （<see cref="DecalDerivation.RefreshCancellable"/>），要看贴花生成了没有、落在表面上没有，不成的当场拒绝。提交时的刷新对每次编辑都做，输入没有变的不重算。
/// 新建的独立对象放在活动盘中心并落床；目标物体在锁定盘上、或结果进入锁定盘时拒绝（InvalidArgument）。
/// 只支持文字来源，SVG 来源回 Unsupported；除底板（plate）之外恰好一个颜色组。独立贴花的效果是 raise 或 plate，投影贴花还可以是 paint、engrave、inlay。
/// </summary>
public static partial class DecalEdit
{
    public const string ShapeMessage = "Decal edit requires op, decal identity, source, groups, placement, params and ownedPath as documented.";
    public const string LandMessage = "Decal does not land on the object's surface.";
    public const string KindMessage = "The placement kind of a decal cannot be changed.";
    public const string PathMessage = "Decal output requires an absolute .3mf path.";
    public const string OwnedMessage = "Decal output cannot replace an existing/protected input.";
    public const string ReuseMessage = "This decal's outline cannot be reused; send its source with a font.";
    public const string SvgMessage = "SVG decals are not available in this engine yet.";
    public const string StandaloneEffectMessage = "Decal group requires a valid filament and effect \"raise\" or \"plate\".";
    public const string ProjectedEffectMessage = "Decal group requires a valid filament and effect paint, raise, engrave, inlay or plate.";

    private static readonly string[] Allowed = ["op", "object", "decal", "source", "groups", "placement", "params", "ownedPath", "part", "fontPath"];

    // ---------------------------------------------------------------- 载荷

    /// <summary>
    /// 形状与 owned 路径检查：字段只限已知名、不重复，载荷不超过 4 MiB；owned 须为绝对 .3mf 路径、目标不存在、所在目录存在。返回 owned 全路径；
    /// 不合格返回 null，<paramref name="error"/> 为应答文字（InvalidArgument）。
    /// </summary>
    public static string? ParseShape(JsonElement p, out string? error)
    {
        error = ShapeMessage;
        if (!ValidFields(p, "ownedPath") || !p.TryGetProperty("ownedPath", out JsonElement owned) || owned.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? path = owned.GetString();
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
        return full;
    }

    /// <summary>载荷字段：对象、不超过 4 MiB；字段只限已知名（另加 <paramref name="extra"/>，如 <c>ownedPath</c>）、不重复；<c>op</c> 为 create / update / delete /
    /// convert。</summary>
    public static bool ValidFields(JsonElement p, string? extra)
    {
        if (p.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(p.GetRawText()) > 4 * 1024 * 1024)
        {
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty f in p.EnumerateObject())
        {
            bool known = f.Name == extra || (f.Name != "ownedPath" && Array.IndexOf(Allowed, f.Name) >= 0);
            if (!known || !seen.Add(f.Name))
            {
                return false;
            }
        }

        return p.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() is "create" or "update" or "delete" or "convert";
    }

    /// <summary>
    /// 解码并编译（形状已查过）：op 与目标字段、来源（文字：<c>{kind:"text", text, fontPath, size}</c>）、组（<c>[{filament, effect}]</c>）、
    /// 放置（<c>{kind:"standalone"}</c>）、参数（<c>{height}</c>）。不合时回 InvalidArgument；SVG 回 Unsupported；字体与缺字回 ImportFailed。
    /// </summary>
    public static DecalEditRequest? Decode(JsonElement p, string owned, int materials, out string code, out string? error)
    {
        code = "InvalidArgument";
        error = ShapeMessage;
        DecalEditOp op = p.GetProperty("op").GetString() switch
        {
            "create" => DecalEditOp.Create,
            "update" => DecalEditOp.Update,
            "convert" => DecalEditOp.Convert,
            _ => DecalEditOp.Delete,
        };
        if (op == DecalEditOp.Convert)
        {
            return DecodeConvert(p, owned, out error);
        }

        if (p.TryGetProperty("part", out _) || p.TryGetProperty("fontPath", out _))
        {
            return null;
        }
        int? obj = null;
        if (p.TryGetProperty("object", out JsonElement o))
        {
            if (o.ValueKind != JsonValueKind.Number || !o.TryGetUInt32(out uint oi))
            {
                return null;
            }

            obj = (int)Math.Min(oi, int.MaxValue);
        }

        ulong? decal = null;
        if (p.TryGetProperty("decal", out JsonElement d))
        {
            if (d.ValueKind != JsonValueKind.Number || !d.TryGetUInt64(out ulong id))
            {
                return null;
            }

            decal = id;
        }

        bool content = op != DecalEditOp.Delete;
        bool hasSource = p.TryGetProperty("source", out _), hasPlacement = p.TryGetProperty("placement", out _);
        if ((op == DecalEditOp.Create) != (decal is null)
            || content != p.TryGetProperty("groups", out _) || content != p.TryGetProperty("params", out _)
            || (op == DecalEditOp.Create ? !hasSource || !hasPlacement : !content && (hasSource || hasPlacement)))
        {
            return null;
        }

        if (!content)
        {
            error = null;
            return new DecalEditRequest(op, obj, decal, null, [], DecalGuards.EmptyMap, owned);
        }

        // 放置：独立对象 {kind:"standalone"}，或投影。create 带 object ⇔ 投影。
        // update 不带放置时 placement 为 null（沿用旧放置）：组效果按五种的并集收、全 paint 组的参数按投影着色解析，Apply 里按旧放置再判。
        DecalPlacement? placement = null;
        if (hasPlacement && (placement = ReadPlacement(p.GetProperty("placement"), out error)) is null)
        {
            return null;
        }

        bool projected = placement is null || placement.Kind == DecalPlacementKind.Projection;
        if (op == DecalEditOp.Create && (obj is not null) != projected)
        {
            error = projected ? "Projected decals require the host object." : "Standalone decals create their own object.";
            return null;
        }

        JsonElement groups = p.GetProperty("groups");
        if (groups.ValueKind != JsonValueKind.Array || groups.GetArrayLength() < 1 || groups.GetArrayLength() > DecalPainter.MaxGroups)
        {
            error = "Decal requires 1..64 groups.";
            return null;
        }

        var specs = new List<(int Filament, string Effect, int? Key)>();
        foreach (JsonElement g in groups.EnumerateArray())
        {
            int fields = g.ValueKind == JsonValueKind.Object ? g.EnumerateObject().Count() : -1;
            int? gk = null;
            if (g.ValueKind == JsonValueKind.Object && g.TryGetProperty("groupKey", out JsonElement kv))
            {
                if (kv.ValueKind != JsonValueKind.Number || !kv.TryGetInt32(out int key) || key < 0 || key > DecalGroups.MaxKey)
                {
                    error = "Decal groupKey must be 0..1023.";
                    return null;
                }

                gk = key;
            }

            if (fields != (gk is null ? 2 : 3) || !g.TryGetProperty("filament", out JsonElement fv)
                || fv.ValueKind != JsonValueKind.Number || !fv.TryGetInt32(out int filament) || filament < 1 || filament > Math.Max(1, materials)
                || !g.TryGetProperty("effect", out JsonElement ev) || Str(ev) is not { } effect
                || !EffectAllowed(effect, projected))
            {
                error = projected ? ProjectedEffectMessage : StandaloneEffectMessage;
                return null;
            }

            specs.Add((filament, effect, gk));
        }

        if (specs.Count(x => x.Effect != DecalGroups.Plate) != 1)
        {
            error = "Text decals need exactly one group that is not a plate.";
            return null;
        }

        bool paintOnly = specs.All(x => x.Effect == DecalGroups.Paint);

        // 参数：只有 paint 组的投影贴花只允许可选 edge（D-DCL-002）；第 1 步形式的独立贴花为 height；其余按 D-DCL-003 3.2 的键（数值按 XmlText.Number 规整，文字原样）。
        JsonElement prm = p.GetProperty("params");
        ImmutableSortedDictionary<string, string> parameters;
        if (!paintOnly)
        {
            error = "Decal params must be an object of known keys.";
            if (prm.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            parameters = DecalGuards.EmptyMap;
            foreach (JsonProperty f in prm.EnumerateObject())
            {
                bool word = f.Name is "profile" or "top" or "plate";
                if (parameters.ContainsKey(f.Name))
                {
                    return null;
                }

                if (word)
                {
                    if (f.Value.ValueKind != JsonValueKind.String)
                    {
                        return null;
                    }

                    parameters = parameters.Add(f.Name, f.Value.GetString()!);
                }
                else
                {
                    if (f.Value.ValueKind != JsonValueKind.Number || !f.Value.TryGetDouble(out double x) || !double.IsFinite(x))
                    {
                        return null;
                    }

                    parameters = parameters.Add(f.Name, Mdl.ThreeMf.Write.XmlText.Number(x));
                }
            }
        }
        else if (projected)
        {
            error = "Projected decal params allow only edge 0.01..0.2 mm.";
            if (prm.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            parameters = DecalGuards.EmptyMap;
            foreach (JsonProperty f in prm.EnumerateObject())
            {
                if (f.Name != "edge" || f.Value.ValueKind != JsonValueKind.Number || !f.Value.TryGetDouble(out double edge) || !double.IsFinite(edge)
                    || edge < DecalPainter.MinEdge || edge > DecalPainter.MaxEdge || parameters.Count != 0)
                {
                    return null;
                }

                parameters = parameters.Add("edge", Mdl.ThreeMf.Write.XmlText.Number(edge));
            }
        }
        else
        {
            return null; // 独立贴花没有 paint 组（上面的组校验已拒）
        }

        if (!hasSource)
        {
            ImmutableArray<DecalGroup>.Builder placeholders = ImmutableArray.CreateBuilder<DecalGroup>(specs.Count);
            foreach ((int filament, string effect, int? key) in specs)
            {
                placeholders.Add(new DecalGroup([], 1, filament, effect) { GroupKey = key });
            }

            error = null;
            return new DecalEditRequest(op, obj, decal, null, placeholders.MoveToImmutable(), parameters, owned) { Placement = placement, KeepSource = true };
        }

        JsonElement src = p.GetProperty("source");
        error = ShapeMessage; // 参数分支改过 error；source 形状不对仍报形状错误
        if (src.ValueKind != JsonValueKind.Object || !src.TryGetProperty("kind", out JsonElement kind))
        {
            return null;
        }

        if (Str(kind) == "svg")
        {
            code = "Unsupported";
            error = SvgMessage;
            return null;
        }

        if (Str(kind) != "text" || !TextSourceFields(src)
            || !src.TryGetProperty("text", out JsonElement tv) || Str(tv) is not { } text || string.IsNullOrWhiteSpace(text)
            || Encoding.UTF8.GetByteCount(text) > 4096 || text.Contains('\0', StringComparison.Ordinal)
            || !src.TryGetProperty("fontPath", out JsonElement fp) || Str(fp) is not { Length: > 0 and <= 4096 } font || !Path.IsPathFullyQualified(font)
            || !src.TryGetProperty("size", out JsonElement sv) || sv.ValueKind != JsonValueKind.Number || !sv.TryGetDouble(out double size)
            || !double.IsFinite(size) || size < 1 || size > 500)
        {
            error = "Text decal requires text (1..4096 UTF-8 bytes), an absolute fontPath and size 1..500 mm.";
            return null;
        }

        if (DecalTextLayout.Read(src, (float)size, out error) is not { } layout)
        {
            return null;
        }

        code = "ImportFailed";
        if (ReadFont(font, out error) is not { } bytes)
        {
            return null;
        }

        if (DecalTextLayout.CollectionError(bytes, layout) is { } collection)
        {
            code = "InvalidArgument";
            error = collection;
            return null;
        }

        TextOutline outline;
        try
        {
            outline = TextShape.Outline(bytes, text, DecalTextLayout.Prop(layout));
        }
        catch (TextToolsException e)
        {
            error = e.Message;
            return null;
        }

        var source = new DecalSource(DecalSourceKind.Text, text, Path.GetFileName(font), Convert.ToHexStringLower(SHA256.HashData(bytes)), layout);
        ImmutableArray<DecalGroup>.Builder compiled = ImmutableArray.CreateBuilder<DecalGroup>(specs.Count);
        foreach ((int filament, string effect, int? key) in specs)
        {
            DecalGroup group = effect == DecalGroups.Plate ? new DecalGroup([], 1, filament, effect) : Compile(outline, filament, effect);
            compiled.Add(group with { GroupKey = key });
        }

        error = null;
        return new DecalEditRequest(op, obj, decal, source, compiled.MoveToImmutable(), parameters, owned) { Placement = placement };
    }

    // 组效果：投影（与不带放置的 update，按并集收）许 paint / raise / engrave / inlay / plate，独立只许 raise / plate。
    private static bool EffectAllowed(string effect, bool projected) =>
        projected ? effect is DecalGroups.Paint or DecalGroups.Raise or DecalGroups.Engrave or DecalGroups.Inlay or DecalGroups.Plate
            : effect is DecalGroups.Raise or DecalGroups.Plate;

    private static bool TextSourceFields(JsonElement src)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty f in src.EnumerateObject())
        {
            if ((f.Name is not ("kind" or "text" or "fontPath" or "size") && Array.IndexOf(DecalTextLayout.Fields, f.Name) < 0) || !seen.Add(f.Name))
            {
                return false;
            }
        }

        return seen.Contains("text") && seen.Contains("fontPath") && seen.Contains("size");
    }

    /// <summary>读字体文件：可读的本地 .ttf / .otf / .ttc、0 &lt; 字节数 ≤ 64 MB；不合时 null 与原因（调用方回 ImportFailed）。</summary>
    internal static byte[]? ReadFont(string font, out string? error)
    {
        error = null;
        try
        {
            string ext = Path.GetExtension(font).ToLowerInvariant();
            var info = new FileInfo(font);
            if (!info.Exists || info.Length == 0 || info.Length > 64L * 1024 * 1024 || (ext != ".ttf" && ext != ".otf" && ext != ".ttc"))
            {
                error = "Font requires a readable local TrueType/OpenType file up to 64MB";
                return null;
            }

            return File.ReadAllBytes(font);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = "Font file is not readable";
            return null;
        }
    }

    // 请求里的字符串字段：类型不是字符串时为 null（按参数不合拒绝；JsonElement.GetString 对非字符串会抛异常）。
    internal static string? Str(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    /// <summary>
    /// 放置载荷：<c>{kind:"standalone"}</c>，或 <c>{kind:"projection", centre:[x,y,z], dir:[..], up:[..], perspective, eyeDistance, lin:[4], off:[2]}</c>
    /// （字段齐全、不多不少），投影按规整。不合时 null。
    /// </summary>
    internal static DecalPlacement? ReadPlacement(JsonElement placement, out string? error)
    {
        error = "Decal placement must be {kind:\"standalone\"} or a projection with centre, dir, up, perspective, eyeDistance, lin and off.";
        if (placement.ValueKind != JsonValueKind.Object || !placement.TryGetProperty("kind", out JsonElement pk))
        {
            return null;
        }

        if (Str(pk) == "standalone")
        {
            return placement.EnumerateObject().Count() == 1 ? new DecalPlacement(DecalPlacementKind.Standalone) : null;
        }

        if (Str(pk) != "projection" || placement.EnumerateObject().Count() != 8
            || Numbers(placement, "centre", 3) is not { } c || Numbers(placement, "dir", 3) is not { } d || Numbers(placement, "up", 3) is not { } u
            || Numbers(placement, "lin", 4) is not { } l || Numbers(placement, "off", 2) is not { } off
            || !placement.TryGetProperty("perspective", out JsonElement pv) || pv.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !placement.TryGetProperty("eyeDistance", out JsonElement ed) || ed.ValueKind != JsonValueKind.Number || !ed.TryGetDouble(out double eye))
        {
            return null;
        }

        var raw = new DecalProjection(new DecalVec(c[0], c[1], c[2]), new DecalVec(d[0], d[1], d[2]), new DecalVec(u[0], u[1], u[2]), pv.GetBoolean(), eye,
            l[0], l[1], l[2], l[3], off[0], off[1]);
        if (DecalProjection.Normalize(raw, out error) is not { } normal)
        {
            return null;
        }

        error = null;
        return new DecalPlacement(DecalPlacementKind.Projection) { Projection = normal };
    }

    private static double[]? Numbers(JsonElement o, string name, int count)
    {
        if (!o.TryGetProperty(name, out JsonElement a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() != count)
        {
            return null;
        }

        var r = new double[count];
        int k = 0;
        foreach (JsonElement e in a.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Number || !e.TryGetDouble(out r[k++]))
            {
                return null;
            }
        }

        return r;
    }

    /// <summary>文字轮廓（字体单位的整数带孔多边形与字形缩放）→ 颜色组，原样存，派生与文字工具逐顶点对应。</summary>
    internal static DecalGroup Compile(TextOutline outline, int filament, string effect = "raise")
    {
        var polygons = ImmutableArray.CreateBuilder<DecalPolygon>(outline.Expolygons.Count);
        foreach (ExPolygon e in outline.Expolygons)
        {
            var holes = ImmutableArray.CreateBuilder<ImmutableArray<Point2>>(e.Holes.Count);
            foreach (List<Point2> h in e.Holes)
            {
                holes.Add([.. h]);
            }

            polygons.Add(new DecalPolygon([.. e.Contour], holes.MoveToImmutable()));
        }

        return new DecalGroup(polygons.MoveToImmutable(), outline.Scale, filament, effect);
    }

    // ---------------------------------------------------------------- 应用

    /// <summary>
    /// 在 <paramref name="current"/> 上应用请求，结果已刷新派生。错误码：目标不存在、盘锁定、待确认的对象为 InvalidArgument；新建与修改时派生失败为 ImportFailed，
    /// 都不提交（编辑前的状态不变）。
    /// </summary>
    public static SessionOutcome Apply(DocumentState current, DecalEditRequest r) => ApplyCancellable(current, r, null, System.Threading.CancellationToken.None);

    /// <summary>
    /// 同上，可取消：派生中途取消抛 <see cref="OperationCanceledException"/>，状态不变。<paramref name="progress"/> 收派生阶段的进度
    /// （二维准备 10、覆盖网格 10–50、零件构造 50–80；可能从多个线程来、不保证递增，由调用方夹住）。
    /// </summary>
    public static SessionOutcome ApplyCancellable(DocumentState current, DecalEditRequest r, Action<int>? progress, System.Threading.CancellationToken cancel)
    {
        if (progress is null)
        {
            return ApplyCore(current, r, cancel);
        }

        Action<string>? previous = DecalSolid.StageSink.Value;
        DecalSolid.StageSink.Value = stage => progress(DecalSolid.StagePercent(stage));
        try
        {
            return ApplyCore(current, r, cancel);
        }
        finally
        {
            DecalSolid.StageSink.Value = previous;
        }
    }

    private static SessionOutcome ApplyCore(DocumentState current, DecalEditRequest r, System.Threading.CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(r);
        if (r.KeepSource && r.Op != DecalEditOp.Update)
        {
            return SessionOutcome.Fail("InvalidArgument", ShapeMessage);
        }

        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        return r.Op == DecalEditOp.Convert ? ConvertPart(current, r, layout, cancel)
            : r.Op != DecalEditOp.Create ? Change(current, r, layout, cancel)
            : r.Placement is { Kind: DecalPlacementKind.Projection } ? CreateProjected(current, r, layout, cancel)
            : Create(current, r, layout, cancel);
    }

    /// <summary>
    /// 在宿主物体上新建投影贴花：物体存在、不在锁定盘、不处于待确认、有宿主零件；派生失败回 ImportFailed，着色叶数为 0 回 InvalidArgument，都不提交。
    /// 着色不改几何，不做落床。
    /// </summary>
    private static SessionOutcome CreateProjected(DocumentState current, DecalEditRequest r, PlateLayout? layout, System.Threading.CancellationToken cancel)
    {
        if (r.ObjectIndex is not int target || target < 0 || target >= current.Objects.Length)
        {
            return SessionOutcome.Fail("InvalidArgument", "Decal target outside model");
        }

        DocumentObject obj = current.Objects[target];
        if (HostRefusal(current, obj, target, layout) is { } refused)
        {
            return refused;
        }

        ulong next = current.NextId;
        if (Identities(null, r.Groups, out string? identity) is not { } groups)
        {
            return SessionOutcome.Fail("InvalidArgument", identity!);
        }

        var decal = new DocumentDecal(next++, Guid.NewGuid(), r.Source!, groups.Groups, r.Placement!, r.Params) { NextGroupKey = groups.Next };
        if (SolidRefusal(decal) is { } solidRefused)
        {
            return solidRefused;
        }

        DocumentState refreshed = DecalDerivation.RefreshCancellable(current with { Objects = current.Objects.SetItem(target, obj with { Decals = obj.Decals.Add(decal) }), NextId = next }, cancel);
        SessionOutcome landed = Landed(refreshed, target, decal.Key);
        return landed.Succeeded && DecalGroups.HasVolume(decal) ? Grounded(landed, current, target, obj, layout) : landed;
    }

    /// <summary>
    /// 组身份：新建时 GroupKey 为 0…n−1、NextGroupKey = n；修改时请求里给出 GroupKey 的组对应已有组（须存在、不重复），未给的新组取 NextGroupKey 并使其加一，
    /// 删组不回收。不合时 null。
    /// </summary>
    internal static (ImmutableArray<DecalGroup> Groups, int Next)? Identities(DocumentDecal? old, ImmutableArray<DecalGroup> groups, out string? error)
    {
        error = null;
        var existing = new HashSet<int>();
        int next = 0;
        if (old is not null)
        {
            for (int i = 0; i < old.Groups.Length; i++)
            {
                existing.Add(DecalGroups.KeyOf(old, i));
            }

            next = DecalGroups.NextKeyOf(old);
        }

        var used = new HashSet<int>();
        ImmutableArray<DecalGroup>.Builder b = ImmutableArray.CreateBuilder<DecalGroup>(groups.Length);
        foreach (DecalGroup g in groups)
        {
            if (g.GroupKey is int k && (old is null || !existing.Contains(k) || !used.Add(k)))
            {
                error = "Decal groupKey must name an existing group of this decal, once.";
                return null;
            }

            b.Add(g);
        }

        for (int i = 0; i < b.Count; i++)
        {
            if (b[i].GroupKey is null)
            {
                if (next > DecalGroups.MaxKey)
                {
                    error = "Decal group keys are exhausted (at most 1024 groups over the decal's life).";
                    return null;
                }

                b[i] = b[i] with { GroupKey = next++ };
            }
        }

        return (b.MoveToImmutable(), next);
    }

    /// <summary>体积贴花的入口校验：组合规则与参数（InvalidArgument）；有体积组且偏置后全部为空时拒绝"偏置后没有图形"。只有 paint 组的贴花照着色校验。</summary>
    private static SessionOutcome? SolidRefusal(DocumentDecal d)
    {
        if (!DecalGroups.HasVolume(d))
        {
            return null;
        }

        if (DecalSolid.Check(d, out DecalSolid.SolidParams? p) is { } error)
        {
            return SessionOutcome.Fail("InvalidArgument", error);
        }

        if (!DecalSolid.NeedsSolid(d))
        {
            return null;
        }

        try
        {
            DecalSolid.Prepare(d, p!);
        }
        catch (DecalDeriveException e) when (e.Message == DecalSolid.EmptyMessage)
        {
            return SessionOutcome.Fail("InvalidArgument", "Decal has no outline left after offset.");
        }
        catch (DecalDeriveException e)
        {
            return SessionOutcome.Fail("ImportFailed", e.Message); // 如原生多边形库不可用：与派生失败同码，不让异常漏出 Apply
        }

        return null;
    }

    private static SessionOutcome Grounded(SessionOutcome landed, DocumentState current, int target, DocumentObject before, PlateLayout? layout)
    {
        DocumentState s = landed.State!;
        DocumentObject after = Dropped(s.Objects[target], before);
        s = s with { Objects = s.Objects.SetItem(target, after) };
        foreach (int? plate in InstanceTransformEdit.Membership(s.Objects, layout)[target])
        {
            if (InstanceTransformEdit.IsLocked(current, layout, plate))
            {
                return SessionOutcome.Fail("InvalidArgument", "Decal result enters a locked plate");
            }
        }

        return SessionOutcome.Ok(s);
    }

    private static SessionOutcome? HostRefusal(DocumentState current, DocumentObject obj, int target, PlateLayout? layout)
    {
        if (obj.Manifest is { Status: DecalStatus.NeedsConfirmation })
        {
            return SessionOutcome.Fail("InvalidArgument", DecalGuards.ConfirmFirstMessage);
        }

        foreach (int? plate in InstanceTransformEdit.Membership(current.Objects, layout)[target])
        {
            if (InstanceTransformEdit.IsLocked(current, layout, plate))
            {
                return SessionOutcome.Fail("InvalidArgument", "Objects on a locked plate cannot be edited");
            }
        }

        foreach (DocumentVolume v in obj.Volumes)
        {
            if (DecalPainter.IsHost(v))
            {
                return null;
            }
        }

        return SessionOutcome.Fail("InvalidArgument", DecalPainter.NoHostMessage + ".");
    }

    private static SessionOutcome Landed(DocumentState refreshed, int target, Guid key)
    {
        DocumentObject built = refreshed.Objects[target];
        if (built.Manifest is not { Status: DecalStatus.Ok })
        {
            return SessionOutcome.Fail("ImportFailed", built.Manifest?.Message ?? "Decal could not be generated");
        }

        DocumentDecal? decal = null;
        foreach (DocumentDecal d in built.Decals)
        {
            decal = d.Key == key ? d : decal;
        }

        long covered = decal is not null && DecalSolid.NeedsSolid(decal) ? DecalDerivation.SolidLanding(built, key).Covered : 0;
        long leaves = decal is null || DecalGroups.HasPaint(decal) || !DecalGroups.HasVolume(decal) ? DecalDerivation.LandedLeaves(built, key) : 0;
        return covered > 0 || leaves > 0 ? SessionOutcome.Ok(refreshed) : SessionOutcome.Fail("InvalidArgument", LandMessage);
    }

    private static SessionOutcome Create(DocumentState current, DecalEditRequest r, PlateLayout? layout, System.Threading.CancellationToken cancel)
    {
        ulong next = current.NextId;
        ulong oid = next++, iid = next++, did = next++;
        int filament = r.Groups[0].Filament;
        if (Identities(null, r.Groups, out string? identity) is not { } groups)
        {
            return SessionOutcome.Fail("InvalidArgument", identity!);
        }

        var decal = new DocumentDecal(did, Guid.NewGuid(), r.Source!, groups.Groups, new DecalPlacement(DecalPlacementKind.Standalone), r.Params) { NextGroupKey = groups.Next };
        if (SolidRefusal(decal) is { } refused)
        {
            return refused;
        }
        string name = r.Source!.Kind == DecalSourceKind.Text ? r.Source.Content : "Decal";

        int plate = layout is null ? 0 : Math.Clamp(current.PlateIndex, 0, layout.PlateCount - 1);
        (double ox, double oy, _) = layout?.Origin(plate) ?? (0, 0, 0);
        double cx = r.Centre?.X ?? (layout is null ? 0 : ox + ((layout.BedMin.X + layout.BedMax.X) / 2));
        double cy = r.Centre?.Y ?? (layout is null ? 0 : oy + ((layout.BedMin.Y + layout.BedMax.Y) / 2));
        var instance = new DocumentInstance(iid, Affine34.Identity with { A03 = cx, A13 = cy }, true, true) { LoadedId = iid }; // 装配位置见下
        instance = instance with { Assemble = instance.Transform, AssembleInitialized = true };
        var obj = new DocumentObject(oid, name, DecalGuards.EmptyMap.Add("extruder", filament.ToString(CultureInfo.InvariantCulture)), [], [], [instance])
        {
            Decals = [decal],
        };

        DocumentState refreshed = DecalDerivation.RefreshCancellable(current with { Objects = current.Objects.Add(obj), NextId = next }, cancel);
        int index = refreshed.Objects.Length - 1;
        DocumentObject built = refreshed.Objects[index];
        if (built.Manifest is not { Status: DecalStatus.Ok })
        {
            return SessionOutcome.Fail("ImportFailed", built.Manifest?.Message ?? "Decal could not be generated");
        }

        built = Dropped(built, null);
        refreshed = refreshed with { Objects = refreshed.Objects.SetItem(index, built) };
        foreach (int? p in InstanceTransformEdit.Membership(refreshed.Objects, layout)[index])
        {
            if (InstanceTransformEdit.IsLocked(current, layout, p))
            {
                return SessionOutcome.Fail("InvalidArgument", "Decal result enters a locked plate");
            }
        }

        return SessionOutcome.Ok(refreshed);
    }

    private static SessionOutcome Change(DocumentState current, DecalEditRequest r, PlateLayout? layout, System.Threading.CancellationToken cancel)
    {
        int target = -1, at = -1;
        for (int o = 0; o < current.Objects.Length && target < 0; o++)
        {
            for (int k = 0; k < current.Objects[o].Decals.Length; k++)
            {
                if (current.Objects[o].Decals[k].Id == r.DecalId)
                {
                    (target, at) = (o, k);
                    break;
                }
            }
        }

        if (target < 0 || (r.ObjectIndex is int given && given != target))
        {
            return SessionOutcome.Fail("InvalidArgument", "Decal target outside model");
        }

        DocumentObject obj = current.Objects[target];
        if (obj.Manifest is { Status: DecalStatus.NeedsConfirmation })
        {
            return SessionOutcome.Fail("InvalidArgument", DecalGuards.ConfirmFirstMessage);
        }

        foreach (int? plate in InstanceTransformEdit.Membership(current.Objects, layout)[target])
        {
            if (InstanceTransformEdit.IsLocked(current, layout, plate))
            {
                return SessionOutcome.Fail("InvalidArgument", "Objects on a locked plate cannot be edited");
            }
        }

        DocumentDecal old = obj.Decals[at];

        if (r.Op == DecalEditOp.Update && r.Placement is null && old.Placement.Kind != DecalPlacementKind.Projection)
        {
            foreach (DecalGroup g in r.Groups)
            {
                if (!EffectAllowed(g.Effect, projected: false))
                {
                    return SessionOutcome.Fail("InvalidArgument", StandaloneEffectMessage);
                }
            }
        }

        DecalPlacement placement = r.Placement ?? old.Placement;
        if (r.Op == DecalEditOp.Update && placement.Kind != old.Placement.Kind)
        {
            return SessionOutcome.Fail("InvalidArgument", KindMessage);
        }

        DocumentObject edited;
        if (r.Op == DecalEditOp.Delete)
        {
            edited = obj with { Decals = obj.Decals.RemoveAt(at) };
        }
        else
        {
            ImmutableArray<DecalGroup> requested = r.Groups;
            DecalSource source = r.Source!;
            if (r.KeepSource)
            {
                if (old.Source.Kind == DecalSourceKind.Svg)
                {
                    return SessionOutcome.Fail("Unsupported", SvgMessage);
                }

                if (Reused(old, requested) is not { } filled)
                {
                    return SessionOutcome.Fail("InvalidArgument", ReuseMessage);
                }

                (requested, source) = (filled, old.Source);
            }

            if (Identities(old, requested, out string? identity) is not { } groups)
            {
                return SessionOutcome.Fail("InvalidArgument", identity!);
            }

            DocumentDecal updated = old with { Source = source, Groups = groups.Groups, Placement = placement, Params = r.Params, NextGroupKey = groups.Next };
            if (SolidRefusal(updated) is { } refused)
            {
                return refused;
            }

            edited = obj with { Decals = obj.Decals.SetItem(at, updated), Volumes = ExplicitConfig(obj, old, updated), Config = ObjectExtruder(obj, old, updated) };
        }

        DocumentState refreshed = DecalDerivation.RefreshCancellable(current with { Objects = current.Objects.SetItem(target, edited) }, cancel);
        if (r.Op == DecalEditOp.Update && placement.Kind == DecalPlacementKind.Projection)
        {
            SessionOutcome landed = Landed(refreshed, target, old.Key);
            return landed.Succeeded && (DecalGroups.HasVolume(old) || DecalGroups.HasVolume(edited.Decals[at])) ? Grounded(landed, current, target, obj, layout) : landed;
        }

        DocumentObject after = refreshed.Objects[target];

        // 改独立贴花派生失败：与投影贴花一样回 ImportFailed、不提交（刷新本身仍保留上次零件，那是读入与宿主变更的路径；
        // 编辑命令若提交，用户收到成功应答而新参数与旧网格并存，切片时才被拦下）。
        if (r.Op == DecalEditOp.Update && after.Manifest is { Status: DecalStatus.Failed } failed)
        {
            return SessionOutcome.Fail("ImportFailed", failed.Message ?? "Decal could not be generated");
        }

        if (r.Op == DecalEditOp.Delete && after.Decals.IsEmpty && after.Volumes.IsEmpty)
        {
            return SessionOutcome.Ok(refreshed with { Objects = refreshed.Objects.RemoveAt(target) });
        }

        // 改高度后网格重新居中：各实例按编辑前的底面高度复位（只动平移，不进输入哈希，不触发重派生）。
        if (!ReferenceEquals(after, edited))
        {
            after = Dropped(after, obj);
            refreshed = refreshed with { Objects = refreshed.Objects.SetItem(target, after) };
        }

        foreach (int? plate in InstanceTransformEdit.Membership(refreshed.Objects, layout)[target])
        {
            if (InstanceTransformEdit.IsLocked(current, layout, plate))
            {
                return SessionOutcome.Fail("InvalidArgument", "Decal result enters a locked plate");
            }
        }

        return SessionOutcome.Ok(refreshed);
    }

    private static ImmutableArray<DecalGroup>? Reused(DocumentDecal old, ImmutableArray<DecalGroup> placeholders)
    {
        DecalGroup? outline = null;
        int count = 0;
        foreach (DecalGroup g in old.Groups.IsDefault ? [] : old.Groups)
        {
            if (g.Effect != DecalGroups.Plate)
            {
                outline = g;
                count++;
            }
        }

        if (count != 1)
        {
            return null;
        }

        ImmutableArray<DecalGroup>.Builder b = ImmutableArray.CreateBuilder<DecalGroup>(placeholders.Length);
        foreach (DecalGroup g in placeholders)
        {
            b.Add(g.Effect == DecalGroups.Plate ? g with { Polygons = [], Scale = 1 } : g with { Polygons = outline!.Polygons, Scale = outline.Scale });
        }

        return b.MoveToImmutable();
    }

    /// <summary>
    /// 顶面方式切换与组耗材改动作用于该贴花已有的派生零件：<c>top</c> 由 follow 改 flat 时，配置里没有 <c>ironing_type</c> 且顶面水平的凸起类零件加 <c>top</c>；
    /// 由 flat 改 follow 时，<c>ironing_type</c> 恰为 <c>top</c> 的删去；体积组的耗材改了时，该组零件的 <c>extruder</c> 改成新值（单零件独立对象见 <see cref="ObjectExtruder"/>）。
    /// </summary>
    private static ImmutableArray<DocumentVolume> ExplicitConfig(DocumentObject o, DocumentDecal old, DocumentDecal updated)
    {
        string oldTop = old.Params.GetValueOrDefault("top", "follow"), newTop = updated.Params.GetValueOrDefault("top", "follow");
        var filaments = new Dictionary<int, int>();
        for (int i = 0; i < updated.Groups.Length; i++)
        {
            int key = DecalGroups.KeyOf(updated, i);
            for (int j = 0; j < old.Groups.Length; j++)
            {
                if (DecalGroups.KeyOf(old, j) == key && old.Groups[j].Filament != updated.Groups[i].Filament && DecalGroups.IsVolume(updated.Groups[i].Effect))
                {
                    filaments[key] = updated.Groups[i].Filament;
                }
            }
        }

        int derived = 0;
        foreach (DocumentVolume v in o.Volumes)
        {
            derived += v.Derived is null ? 0 : 1;
        }

        bool single = old.Placement.Kind == DecalPlacementKind.Standalone && derived == 1;
        bool staysSingle = single && SolePartGroup(updated) >= 0; // 单零件变多零件时，原零件不能再靠物体耗材，写上自己组的耗材
        bool horizontal = DecalSolid.TopHorizontal(o, updated);
        ImmutableArray<DocumentVolume>.Builder b = o.Volumes.ToBuilder();
        for (int k = 0; k < b.Count; k++)
        {
            if (b[k].Derived is not { } origin || origin.DecalKey != old.Key)
            {
                continue;
            }

            ImmutableSortedDictionary<string, string> config = b[k].Config;
            bool raiseLike = b[k].Type == DocumentVolumeType.ModelPart;
            if (raiseLike && oldTop != "flat" && newTop == "flat" && horizontal && !config.ContainsKey("ironing_type"))
            {
                config = config.Add("ironing_type", "top");
            }
            else if (raiseLike && oldTop == "flat" && newTop != "flat" && config.GetValueOrDefault("ironing_type") == "top")
            {
                config = config.Remove("ironing_type");
            }

            int group = origin.Seq >= DecalSolid.PlateSeq ? origin.Seq - DecalSolid.PlateSeq : origin.Seq >= DecalSolid.InlaySeqBase ? origin.Seq - DecalSolid.InlaySeqBase : origin.Seq;
            if (origin.Seq != DecalSolid.EngraveSeq)
            {
                // 写零件耗材：单零件变多零件；组耗材改了（多零件，或单零件但零件自己带着 extruder——它优先于物体耗材，必须同步）。
                // 组耗材 0 也是合法值（零件 extruder = 0 即跟随物体，与新零件初始配置一致），"不写"用 −1 表示。
                int f = (single && !staysSingle) || filaments.ContainsKey(group) && (!single || config.ContainsKey("extruder")) ? FilamentOfKey(updated, group) : -1;
                if (f >= 0)
                {
                    config = config.SetItem("extruder", f.ToString(CultureInfo.InvariantCulture));
                }
            }

            if (!ReferenceEquals(config, b[k].Config))
            {
                b[k] = b[k] with { Config = config };
            }
        }

        return b.MoveToImmutable();
    }

    // 单零件独立对象：耗材在物体配置里。更新后只派生一个零件时，物体耗材取该零件所在组的耗材——
    // 不论零件沿用还是新建、原来是一个还是多个零件（新建的唯一零件不带 extruder，只能靠物体耗材）。
    private static ImmutableSortedDictionary<string, string> ObjectExtruder(DocumentObject o, DocumentDecal old, DocumentDecal updated)
    {
        if (old.Placement.Kind != DecalPlacementKind.Standalone || o.Decals.Length != 1 || SolePartGroup(updated) is not (>= 0 and var g))
        {
            return o.Config;
        }

        if (updated.Groups[g].Filament < 1)
        {
            return o.Config; // 组耗材 0（耗材槽被删）：独立对象没有宿主可跟随，物体耗材保持原样
        }

        string f = updated.Groups[g].Filament.ToString(CultureInfo.InvariantCulture);
        return o.Config.GetValueOrDefault("extruder") == f ? o.Config : o.Config.SetItem("extruder", f);
    }

    // 更新后贴花只派生一个零件时，该零件所在组的下标；否则 −1。按角色计数：raise、plate 各一个零件，inlay 两个，全部 engrave 合一个；
    // 偏置后被丢弃的组只会让实际零件更少（多算时零件带上自己组的耗材，结果仍对）。
    private static int SolePartGroup(DocumentDecal d)
    {
        int parts = 0, sole = -1;
        bool engrave = false;
        for (int i = 0; i < d.Groups.Length; i++)
        {
            switch (d.Groups[i].Effect)
            {
                case DecalGroups.Raise or DecalGroups.Plate:
                    parts++;
                    sole = i;
                    break;
                case DecalGroups.Inlay:
                    parts += 2;
                    break;
                case DecalGroups.Engrave when !engrave:
                    engrave = true;
                    parts++;
                    break;
            }
        }

        return parts == 1 && sole >= 0 ? sole : -1;
    }

    // GroupKey 为 key 的组的耗材；没有该组为 −1。
    private static int FilamentOfKey(DocumentDecal d, int key)
    {
        for (int i = 0; i < d.Groups.Length; i++)
        {
            if (DecalGroups.KeyOf(d, i) == key)
            {
                return d.Groups[i].Filament;
            }
        }

        return -1;
    }

    /// <summary>
    /// 各实例沿 Z 平移：<paramref name="before"/> 为 null 时落床（最低点到 Z = 0），否则让最低点回到编辑前该实例的最低点。
    /// 只改实例平移（输入哈希只含线性部分），清单仍命中。
    /// </summary>
    private static DocumentObject Dropped(DocumentObject o, DocumentObject? before)
    {
        ImmutableArray<DocumentInstance>.Builder insts = o.Instances.ToBuilder();
        for (int k = 0; k < insts.Count; k++)
        {
            if (PlateLayout.WorldBounds(o, insts[k]) is not { } now)
            {
                continue;
            }

            double goal = before is not null && k < before.Instances.Length && PlateLayout.WorldBounds(before, before.Instances[k]) is { } was ? was.MinZ : 0;
            if (now.MinZ != goal)
            {
                Affine34 t = insts[k].Transform;
                insts[k] = insts[k] with { Transform = t with { A23 = t.A23 + goal - now.MinZ } };
            }
        }

        return o with { Instances = insts.ToImmutable() };
    }
}
