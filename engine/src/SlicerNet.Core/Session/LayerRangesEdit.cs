using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Config;
using SlicerNet.Core.Mdl.ThreeMf.Write;

namespace SlicerNet.Core.Session;

/// <summary>整表替换里的一段（已过形状检查）：起止点（mm）、来源段下标（-1 为新段）与配置（键 → 原文）。</summary>
public sealed record LayerRangeInput(double Min, double Max, int From, ImmutableSortedDictionary<string, string> Config);

/// <summary>一次高度范围编辑（已过形状检查）：对象下标与整张新表；<see cref="OwnedPath"/> 只在模型模式有。</summary>
public sealed record LayerRangesEditRequest(int ObjectIndex, ImmutableArray<LayerRangeInput> Ranges, string OwnedPath);

/// <summary>
/// 高度范围的整表替换，照官方 Snapmaker Orca 2.4.1：范围是对象的 <c>layer_config_ranges</c>，增删拆改由界面算好，引擎只收整张新表、一次提交，并且只检查新的或改过的值。
/// 每段带 <c>from</c>（由现有第几段而来，新段为 -1；<see cref="DocumentObject.LayerRanges"/> 为 null 时只能是 -1）；与 <c>from</c> 段相同的 min、max、配置项原样接受（旧工程里的负起点、
/// 越界耗材不因改别处而整表失败）；
/// 新的或改过的：min、max 为有限数且 0 ≤ min，配置只收 <c>layer_height</c>、<c>extruder</c>（0..耗材数）与区域类键（<see cref="ObjectConfigEdit.IsProcessKey"/>）。min ≥
/// max 的段照原版保留，不查重叠。
/// 提交后按 (min, max) 稳定排序；整表与现有相同时不提交（<c>changed</c> 为 false）。
/// </summary>
public static class LayerRangesEdit
{
    public const string Command = "layer-ranges-edit";

    public const string ProjectCommand = "project-layer-ranges-edit";

    public const string ShapeMessage =
        "layer-ranges-edit takes object, ranges [{min, max, from, config}] and ownedPath.";

    public const string ProjectShapeMessage =
        "project-layer-ranges-edit edit takes objectId and ranges [{min, max, from, config}].";

    public const string RangeShapeMessage =
        "Each layer range needs exactly min and max (numbers), from (integer, -1 for a new range) and config (object of string values).";

    public const string OutsideMessage = "Layer range edit target outside model";

    public const string FromMessage = "Layer range from does not name an existing range";

    public const string BoundsMessage = "Layer range bounds must be finite and the start must not be negative";

    public const string ExtruderMessage = "extruder outside the available filament slots";

    public const string LayerHeightMessage = "layer_height must be a positive number";

    public const int MaxRanges = 1024;

    public const int MaxKeys = 512;

    private const int MaxValueBytes = 64 * 1024;

    private const int MaxPayloadBytes = 4 * 1024 * 1024;

    private const string ExtruderKey = "extruder";

    private const string LayerHeightKey = "layer_height";

    private static readonly string[] Fields = ["object", "ranges", "ownedPath"];

    private static readonly string[] ProjectFields = ["objectId", "ranges"];

    private static readonly string[] RangeFields = ["min", "max", "from", "config"];

    // ---------------------------------------------------------------- 载荷

    /// <summary>模型模式载荷 <c>{object, ranges, ownedPath}</c>（对象为场景摘要下标）。字段恰好这些、不重复；owned 路径须是新的绝对 .3mf 路径（同 <c>volume-edit</c>）。</summary>
    public static LayerRangesEditRequest? Parse(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        if (payload.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(payload.GetRawText()) > MaxPayloadBytes || !ExactFields(payload, Fields))
        {
            return null;
        }

        JsonElement o = payload.GetProperty("object");
        if (o.ValueKind != JsonValueKind.Number || !o.TryGetInt32(out int objectIndex) || objectIndex < 0
            || payload.GetProperty("ownedPath") is not { ValueKind: JsonValueKind.String } owned)
        {
            return null;
        }

        if (Ranges(payload.GetProperty("ranges"), out error) is not { } ranges)
        {
            return null;
        }

        string text = owned.GetString()!;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32768 || text.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(text)
            || InstanceTransformEdit.CheckOwnedPath(text, out string? full) is not null)
        {
            error = "layer-ranges-edit requires a new absolute owned .3mf path.";
            return null;
        }

        error = null;
        return new LayerRangesEditRequest(objectIndex, ranges, full!);
    }

    /// <summary><c>ranges</c>：至多 <see cref="MaxRanges"/> 段的数组，每段恰好 <c>min</c>、<c>max</c>、<c>from</c>、<c>config</c>。</summary>
    private static ImmutableArray<LayerRangeInput>? Ranges(JsonElement list, out string? error)
    {
        error = RangeShapeMessage;
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > MaxRanges)
        {
            return null;
        }

        var b = ImmutableArray.CreateBuilder<LayerRangeInput>(list.GetArrayLength());
        foreach (JsonElement r in list.EnumerateArray())
        {
            if (!ExactFields(r, RangeFields))
            {
                return null;
            }

            JsonElement min = r.GetProperty("min"), max = r.GetProperty("max"), from = r.GetProperty("from"), config = r.GetProperty("config");
            if (min.ValueKind != JsonValueKind.Number || !min.TryGetDouble(out double lo) || max.ValueKind != JsonValueKind.Number || !max.TryGetDouble(out double hi)
                || from.ValueKind != JsonValueKind.Number || !from.TryGetInt32(out int f) || f < -1 || config.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var cfg = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            foreach (JsonProperty p in config.EnumerateObject())
            {
                string? value = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null;
                if (value is null || cfg.ContainsKey(p.Name) || p.Name.Length == 0 || cfg.Count >= MaxKeys || Encoding.UTF8.GetByteCount(value) > MaxValueBytes
                    || value.Contains('\0', StringComparison.Ordinal) || p.Name.Contains('\0', StringComparison.Ordinal))
                {
                    return null;
                }

                cfg[p.Name] = value;
            }

            b.Add(new LayerRangeInput(lo, hi, f, cfg.ToImmutable()));
        }

        error = null;
        return b.MoveToImmutable();
    }

    // ---- 模型模式 ----

    /// <summary>模型模式：对 <paramref name="current"/> 施行 <paramref name="request"/>。整表与现有相同时 <paramref name="changed"/> 为 false、状态不变。</summary>
    public static SessionOutcome Apply(DocumentState current, LayerRangesEditRequest request, out bool changed)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(request);
        return Build(current, request.ObjectIndex, request.Ranges, out changed);
    }

    // ---- 工程模式 ----

    /// <summary>工程模式（<c>project-layer-ranges-edit</c>）：<paramref name="edit"/> 为 <c>{objectId, ranges}</c>（实体 ID）。对象换成下标后同模型模式；盘成员不变，
    /// 最后做各盘设置校验。</summary>
    public static ProjectGeomOutcome Project(DocumentState state, ProjectFacts facts, JsonElement edit, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", ProjectGeomEdit.Unsupported);
        }

        if (!ExactFields(edit, ProjectFields) || edit.GetProperty("objectId") is not { ValueKind: JsonValueKind.Number } idValue
            || !idValue.GetRawText().All(c => c is >= '0' and <= '9') || !idValue.TryGetUInt64(out ulong objectId) || objectId == 0)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", ProjectShapeMessage);
        }

        if (Ranges(edit.GetProperty("ranges"), out string? error) is not { } ranges)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", error);
        }

        int index = -1;
        for (int o = 0; o < state.Objects.Length && index < 0; o++)
        {
            index = state.Objects[o].Id == objectId ? o : -1;
        }

        if (index < 0)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", ProjectGeomEdit.UnknownIdentity);
        }

        cancel.ThrowIfCancellationRequested();
        SessionOutcome built = Build(state, index, ranges, out _);
        if (!built.Succeeded || built.State is not { } candidate)
        {
            return ProjectGeomOutcome.Fail(built);
        }

        return ProjectGeomEdit.ValidatePlates(candidate, facts, "ConfigurationInvalid") is { } invalid ? invalid : ProjectGeomOutcome.Ok(candidate);
    }

    // ---------------------------------------------------------------- 施行

    internal static SessionOutcome Build(DocumentState current, int objectIndex, ImmutableArray<LayerRangeInput> ranges, out bool changed)
    {
        changed = false;
        if (objectIndex < 0 || objectIndex >= current.Objects.Length)
        {
            return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
        }

        DocumentObject obj = current.Objects[objectIndex];
        ImmutableArray<DocumentLayerRange> existing = obj.LayerRanges ?? [];
        int filaments = MixedFilamentEdit.FilamentIdLimit(current.MixConfig); // 混色虚拟号同样可选（含读入时开关开的自动行，D-MIX-008）
        var next = new List<DocumentLayerRange>(ranges.Length);
        foreach (LayerRangeInput r in ranges)
        {
            if (r.From >= existing.Length || (obj.LayerRanges is null && r.From != -1))
            {
                return SessionOutcome.Fail("InvalidArgument", FromMessage);
            }

            DocumentLayerRange? source = r.From >= 0 ? existing[r.From] : null;
            bool minKept = source is not null && source.MinZ.CompareTo(r.Min) == 0;
            bool maxKept = source is not null && source.MaxZ.CompareTo(r.Max) == 0;
            if ((!minKept && (!double.IsFinite(r.Min) || r.Min < 0)) || (!maxKept && !double.IsFinite(r.Max)))
            {
                return SessionOutcome.Fail("InvalidArgument", BoundsMessage);
            }

            var config = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> kv in r.Config)
            {
                if (source is not null && source.Config.TryGetValue(kv.Key, out string? old) && string.Equals(old, kv.Value, StringComparison.Ordinal))
                {
                    config[kv.Key] = kv.Value; // 旧值原样通过
                    continue;
                }

                if (Checked(kv.Key, kv.Value, filaments, out string? stored) is { } refused)
                {
                    return refused;
                }

                config[kv.Key] = stored!;
            }

            next.Add(new DocumentLayerRange(r.Min, r.Max, config.ToImmutable()));
        }

        // 原版 t_layer_config_ranges 按 (min, max) 有序；稳定排序，键相同的段保持请求次序（读入与切片同键后者生效）。
        ImmutableArray<DocumentLayerRange> sorted = [.. next.OrderBy(x => x.MinZ).ThenBy(x => x.MaxZ)];
        if (obj.LayerRanges is { } now && Same(now, sorted))
        {
            return SessionOutcome.Ok(current);
        }

        changed = true;
        return SessionOutcome.Ok(current with { Objects = current.Objects.SetItem(objectIndex, obj with { LayerRanges = sorted }) });
    }

    /// <summary>新的或改过的配置项：<c>extruder</c> 为 0..耗材数的整数；<c>layer_height</c> 为正的有限数；其余须是区域类键且读得成。</summary>
    private static SessionOutcome? Checked(string key, string text, int filaments, out string? stored)
    {
        stored = null;
        if (key == ExtruderKey)
        {
            // 同 object-config：全串为十进制整数（不收空白与正号）。
            if (text.Length == 0 || text[0] == '+' || char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1])
                || !int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int e) || e < 0 || e > filaments)
            {
                return SessionOutcome.Fail("InvalidArgument", ExtruderMessage);
            }

            stored = e.ToString(CultureInfo.InvariantCulture);
            return null;
        }

        if (key != LayerHeightKey && !ObjectConfigEdit.IsProcessKey(key, part: true))
        {
            return SessionOutcome.Fail("ConfigurationInvalid", "Unsupported layer range option: " + key);
        }

        if (!NativeOptionCodec.TryCanonicalize(key, text, out string canonical, out _))
        {
            return SessionOutcome.Fail("ConfigurationInvalid", key + ": invalid value");
        }

        // 层高：只要求正的有限数；上下限由界面照原版参数页检查。
        if (key == LayerHeightKey && (!ConfigNumber.TryParseDouble(canonical, out double h) || !double.IsFinite(h) || h <= 0))
        {
            return SessionOutcome.Fail("InvalidArgument", LayerHeightMessage);
        }

        stored = NativeOptionCodec.KeepsExact(key, text, canonical) ? text : canonical;
        return null;
    }

    private static bool Same(ImmutableArray<DocumentLayerRange> a, ImmutableArray<DocumentLayerRange> b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            if (!a[i].SameAs(b[i]))
            {
                return false;
            }
        }

        return true;
    }

    // ---- 读取（各处改看会话）----

    /// <summary>对象有没有高度范围：会话数据（<see cref="DocumentObject.LayerRanges"/> 不为 null）时看它；未解析的对象照旧看源包里本对象的段（<paramref name="unreadable"/>：源包读不出或已变）
    /// 。</summary>
    internal static bool HasRanges(DocumentState s, DocumentObject o, out bool unreadable)
    {
        unreadable = false;
        if (o.LayerRanges is { } ranges)
        {
            return !ranges.IsEmpty;
        }

        if (o.SourceObject <= 0 || s.Source is not { } src)
        {
            return false;
        }

        try
        {
            var map = new SortedDictionary<int, int> { [o.SourceObject] = 1 };
            return SourcePackage.Open(src).TryRead(ProjectArtefactParts.LayerRangesEntry, out byte[] bytes) && ProjectArtefactParts.RemapXml(bytes, map) is not null;
        }
        catch (Exception e) when (e is ThreeMfWriteException or IOException or UnauthorizedAccessException)
        {
            unreadable = true;
            return false;
        }
    }

    /// <summary>会话高度范围里的耗材（<c>extruder</c> 读得成正整数的，1 起）；读法同源包路径（去空白的整数）。</summary>
    internal static void AddExtruders(ImmutableArray<DocumentLayerRange> ranges, ISet<int> used)
    {
        foreach (DocumentLayerRange r in ranges)
        {
            if (r.Config.TryGetValue(ExtruderKey, out string? text) && int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int e) && e > 0)
            {
                used.Add(e);
            }
        }
    }

    /// <summary>摘要里的 <c>layerRanges</c>（本库扩展）：null（未解析）或 <c>[{min, max, config}]</c>，次序即会话次序（<c>from</c> 的下标）。</summary>
    internal static void WriteSummary(Utf8JsonWriter w, DocumentObject o)
    {
        if (o.LayerRanges is not { } ranges)
        {
            w.WriteNull("layerRanges");
            return;
        }

        w.WriteStartArray("layerRanges");
        foreach (DocumentLayerRange r in ranges)
        {
            w.WriteStartObject();
            w.WriteStartObject("config");
            foreach (KeyValuePair<string, string> kv in r.Config)
            {
                w.WriteString(kv.Key, kv.Value);
            }

            w.WriteEndObject();
            w.WriteNumber("max", r.MaxZ);
            w.WriteNumber("min", r.MinZ);
            w.WriteEndObject();
        }

        w.WriteEndArray();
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
