using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Config;
using SlicerNet.Core.Mdl.ThreeMf.Write;
using SlicerNet.Core.Mixed;

namespace SlicerNet.Core.Session;

/// <summary>混色配方（S-WRK-001）：<c>mixed-filament-describe</c> / <c>-preview</c> / <c>-edit</c>，照 RC2 适配层翻译〔mixed_filament_helpers.inc、
/// mixed_filament.inc、mixed_filament_sync.inc〕。失败一律抛 <see cref="MixedFilamentException"/>，调用方回 <c>ConfigurationInvalid</c>。</summary>
public static partial class MixedFilamentEdit
{
    public const string QueryShapeMessage = "Mixed query requires optional serialized configuration and preview edit.";
    public const string EditShapeMessage = "Mixed model edit requires edit and ownedPath.";
    public const string PathMessage = "Mixed output requires a new absolute .3mf path.";
    public const string OwnedMessage = "Mixed output cannot replace existing files or protected input.";

    private const int Physical = 4;

    /// <summary>对象 / 部件上引用耗材的键〔mixed_filament_helpers.inc <c>bridge_mixed_used</c>、<c>bridge_mixed_remap</c>〕。</summary>
    private static readonly string[] MaterialKeys = ["extruder", "wall_filament", "sparse_infill_filament", "solid_infill_filament", "support_filament", "support_interface_filament"];

    private static readonly string[] EditFields = ["operation", "recipe", "stableId", "targetColor", "minimumMixPercent", "sourceAssignments", "synchronization"];

    // ---------------------------------------------------------------- 载荷

    /// <summary>
    /// describe / preview 载荷〔WorkerHost.MixedFilament.cs HandleMixedQuery〕：只能有 <c>configuration</c> 与 <c>edit</c>，preview 必须有 edit，describe 不能有。
    /// </summary>
    public static bool ValidQuery(JsonElement p, bool preview) =>
        p.ValueKind == JsonValueKind.Object && Bounded(p) && p.EnumerateObject().All(v => v.Name is "configuration" or "edit")
        && preview == p.TryGetProperty("edit", out _);

    /// <summary>edit 载荷：恰为 edit 与 ownedPath，路径为新的绝对 .3mf；返回 null 时 <paramref name="error"/> 为应答文本。</summary>
    public static string? ParseEditPath(JsonElement p, out string? error)
    {
        error = EditShapeMessage;
        if (p.ValueKind != JsonValueKind.Object || !Bounded(p) || p.EnumerateObject().Count() != 2 || !p.TryGetProperty("edit", out _)
            || !p.TryGetProperty("ownedPath", out JsonElement o) || o.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? path = o.GetString();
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

    /// <summary>原版 <c>bridge_mixed_request</c>：UTF-8 不超过 262144 字节。</summary>
    private static bool Bounded(JsonElement p) => Encoding.UTF8.GetByteCount(p.GetRawText()) <= 262144;

    // ---------------------------------------------------------------- 查询

    /// <summary><c>orca_model_mixed_filament_query_json</c>：给了 <c>configuration</c> 时以缺省配置叠这些序列化串、模型为空；否则用会话配置与模型。有 <c>edit</c> 时在副本上预演。
    /// 成功时第二项为状态 JSON。</summary>
    public static (SessionOutcome Outcome, byte[]? State) Query(DocumentState s, JsonElement payload)
    {
        ArgumentNullException.ThrowIfNull(s);
        try
        {
            SessionConfig c = QueryConfig(s.MixConfig, payload, s.MixSwitchAdded);
            ImmutableArray<DocumentObject> objects = payload.TryGetProperty("configuration", out _) ? [] : s.Objects;
            string? target = null;
            if (payload.TryGetProperty("edit", out JsonElement edit))
            {
                if (LegacyAuto(c))
                {
                    return (SessionOutcome.Fail("Unsupported", "Persisted automatic mixed recipes cannot be edited losslessly by this engine; original definitions retained"), null);
                }

                (c, objects) = Edit(c, objects, edit, s, new SortedSet<int>());
                if (edit.TryGetProperty("targetColor", out JsonElement tc) && tc.ValueKind == JsonValueKind.String && MixReach.IsHex(tc.GetString()))
                {
                    target = tc.GetString();
                }
            }

            return (new SessionOutcome(SessionOutcome.Success, null), State(c, objects, target));
        }
        catch (MixedFilamentException e)
        {
            return (SessionOutcome.Fail("ConfigurationInvalid", e.Message), null);
        }
    }

    /// <summary><c>orca_model_mixed_filament_edit_json</c>：自动配方回 Unsupported；synchronize 经 <paramref name="select"/> 换设备耗材预设后重映射，其余照
    /// <see cref="Edit"/>；整体校验（盘锁不挡，同原版）；返回候选状态。</summary>
    /// <param name="select">按改过的选择请求重新组合配置（<see cref="PresetSelection.Select"/> 的包装）。</param>
    public static SessionOutcome Apply(DocumentState s, JsonElement edit, Func<DocumentState, PresetSelectionRequest, string, SessionOutcome> select)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(select);
        try
        {
            // 模型文档读入时开关开：照工程模式的派生配置叠上宿主开关键再编辑，结果配置去掉这个键（D-MIX-008）。
            bool hostSwitch = s.MixSwitchAdded;
            SessionConfig source = s.MixConfig;
            if (LegacyAuto(source))
            {
                return SessionOutcome.Fail("Unsupported", "Persisted automatic mixed recipes cannot be edited by this engine; original definitions retained");
            }

            EditFieldsCheck(edit);
            bool synchronize = edit.TryGetProperty("operation", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "synchronize";
            SessionConfig config;
            ImmutableArray<DocumentObject> objects;
            PresetSelectionState? presets = s.Presets;
            ImmutableArray<DocumentPlate> plates = s.Plates;
            SlicerNet.Core.Mdl.CustomGcodeInfo? synthetic = s.SyntheticPlateGcodes;
            ulong scratchId = 0;
            if (synchronize)
            {
                if (s.Presets?.Sources is not { } sources)
                {
                    throw new MixedFilamentException("Select U1 presets before synchronizing device recipes");
                }

                JsonElement sync = Get(edit, "synchronization");
                (PresetSelectionRequest request, string requestJson) = SyncRequest(sources.Request, s.Presets.RequestJson, sync);
                SessionOutcome composed = select(s, request, requestJson);
                if (composed.State is not { } selected)
                {
                    throw new MixedFilamentException(composed.Message ?? "Device filament preset or color is invalid for this printer");
                }

                config = SyncModelConfig(source, selected.Config);
                presets = selected.Presets;
                // 各盘逐层换料 / 换色命令先改写〔mixed_filament_sync.inc〕。
                plates = RemapPlateGcodes(s.Plates, sync, config);
                synthetic = s.Plates.IsEmpty && s.SyntheticPlateGcodes is { } own
                    ? RemapPlateGcodes([ModelPlates.EmptyPlate(ref scratchId) with { CustomGcodes = own }], sync, config)[0].CustomGcodes
                    : s.SyntheticPlateGcodes;
                (config, objects) = SyncRemap(config, s.Objects, sync, s);
            }
            else
            {
                (config, objects) = Edit(source, s.Objects, edit, s, new SortedSet<int>());
            }

            if (hostSwitch)
            {
                config = config.Without(MixedFilamentManager.AutoGenerateKey);
            }

            if (SessionConfigValidation.FirstProblem(config.ExactMap) is { } invalid)
            {
                throw new MixedFilamentException(invalid);
            }

            // 盘锁不挡配方 / 同步 / 重映射（对齐原版）：官方 Orca / Bambu 的 is_locked 只挡摆放与自动朝向，改耗材、颜色与物体耗材分配不受限制。RC2 的"任一盘锁定即拒"是本产品自加规则，已撤。

            return SessionOutcome.Ok(s with { Config = config, Objects = objects, Presets = presets, Plates = plates, SyntheticPlateGcodes = synthetic });
        }
        catch (MixedFilamentException e)
        {
            return SessionOutcome.Fail("ConfigurationInvalid", e.Message);
        }
    }

    /// <summary>会话当前的状态 JSON（edit 应答的 <c>state</c>）；读不出时 null。</summary>
    public static byte[]? CurrentState(DocumentState s)
    {
        ArgumentNullException.ThrowIfNull(s);
        try
        {
            return State(s.MixConfig, s.Objects);
        }
        catch (MixedFilamentException)
        {
            return null;
        }
    }

    /// <summary>场景摘要的 <c>mixedFilaments</c>〔<c>bridge_mixed_palette</c>〕：启用且未删除的配方行，虚拟号自 5 起。没有定义或读不出时为空。</summary>
    /// <param name="autoRows">读入时开关开的模型文档（D-MIX-008）：定义串为空时也照建表写出自动行。工程摘要不传（行为不变）。</param>
    internal static void WritePalette(Utf8JsonWriter w, SessionConfig c, bool autoRows = false)
    {
        w.WriteStartArray();
        if (Definitions(c).Length > 0 || (autoRows && SceneValidation.AutoGenerateOn(c)))
        {
            try
            {
                MixedFilamentManager m = Manager(c);
                int vid = Physical;
                foreach (MixedFilament r in m.MixedFilaments)
                {
                    if (r.Enabled && !r.Deleted)
                    {
                        Row(w, r, ++vid);
                    }
                }
            }
            catch (MixedFilamentException)
            {
                // 原版摘要读不出时整个命令失败；这里摘要还要给几何，只略去配方列表。
            }
        }

        w.WriteEndArray();
    }

    /// <summary>
    /// <c>bridge_mixed_query_config</c>：没有 configuration 时用会话配置；有时为缺省配置叠上各序列化串（未知键或值不合法即拒）。
    /// </summary>
    /// <param name="hostSwitch">会话是读入时开关开的模型文档（D-MIX-008）：给了 configuration 时同样叠上宿主开关键（配置里没有这个键时）。</param>
    private static SessionConfig QueryConfig(SessionConfig current, JsonElement payload, bool hostSwitch = false)
    {
        if (!payload.TryGetProperty("configuration", out JsonElement config))
        {
            return current;
        }

        if (config.ValueKind != JsonValueKind.Object)
        {
            throw new MixedFilamentException("configuration must contain serialized native strings");
        }

        var pairs = new List<KeyValuePair<string, string>>();
        foreach (JsonProperty p in config.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.String || !NativeOptionCodec.TryCanonicalize(p.Name, p.Value.GetString()!, out string canonical, out _))
            {
                throw new MixedFilamentException("Unknown or invalid configuration field");
            }

            pairs.Add(new(p.Name, canonical));
        }

        SessionConfig composed = SessionConfig.Defaults.Overlay(pairs);
        return hostSwitch && !composed.TryGet(MixedFilamentManager.AutoGenerateKey, out _) ? composed.With(MixedFilamentManager.AutoGenerateKey, "1") : composed;
    }

    // ---- 配方表 ----

    /// <summary><c>bridge_mixed_colors</c>：恰好 4 个物理耗材颜色，各为合法十六进制色。</summary>
    private static List<string> Colors(SessionConfig c)
    {
        if (!c.TryGet("filament_colour", out string text) || !NativeOptionCodec.TryGetItems("filament_colour", text, out string[] items) || items.Length != Physical)
        {
            throw new MixedFilamentException("U1 mixing requires exactly four physical filament colours");
        }

        foreach (string s in items)
        {
            if (!ColorDecomposeRecipe.HexToRgb(s, out _))
            {
                throw new MixedFilamentException("Invalid physical filament colour");
            }
        }

        return [.. items];
    }

    /// <summary><c>mixed_filament_definitions</c> 的原值（反序列化后的串）。</summary>
    private static string Definitions(SessionConfig c) =>
        c.TryGet("mixed_filament_definitions", out string text) && NativeOptionCodec.TryGetItems("mixed_filament_definitions", text, out string[] items) && items.Length > 0
            ? items[0] : string.Empty;

    /// <summary>材料数〔RC2 <c>bridge_material_count</c>〕：没有混色定义时为声明的耗材槽数（<c>filament_settings_id</c>，没有时 <c>filament_colour</c> 的项数，都没有为 1），否则为
    /// 4 + 启用的混色行数。定义读不出时抛 <see cref="MixedFilamentException"/>。</summary>
    public static int MaterialCount(SessionConfig c)
    {
        ArgumentNullException.ThrowIfNull(c);
        // 宿主开关开时照切片侧建表（MixedFilamentSetup.FromConfig）：N 为物理耗材数（filament_map 的项数），颜色按 N 截补，清空 → 自动生成 C(N, 2) 配对行 → 读入定义串，材料数 = N + 启用的行数。
        // 不经编辑层的"恰为 4 个物理耗材"限制。
        if (AutoTable(c) is { } auto)
        {
            return auto.Table.TotalFilaments(auto.Physical);
        }

        if (Definitions(c).Length == 0)
        {
            foreach (string key in (ReadOnlySpan<string>)["filament_settings_id", "filament_colour"])
            {
                if (c.TryGet(key, out string text) && NativeOptionCodec.TryGetItems(key, text, out string[] items) && items.Length > 0)
                {
                    return items.Length;
                }
            }

            return 1;
        }

        return Manager(c).TotalFilaments(Physical);
    }

    /// <summary>宿主开关开时照切片侧建表（MixedFilamentSetup.FromConfig）：N 为物理耗材数（<c>filament_map</c> 的项数，没有时 <c>filament_settings_id</c>、<c>filament_colour</c>），
    /// 颜色按 N 截补，清空 → 自动生成 C(N, 2) 配对行 → 读入定义串。开关关或读不出物理耗材数时为 null。不经编辑层的"恰为 4 个物理耗材"限制。</summary>
    private static (MixedFilamentManager Table, int Physical)? AutoTable(SessionConfig c)
    {
        if (!SceneValidation.AutoGenerateOn(c))
        {
            return null;
        }

        int n = 0;
        foreach (string key in (ReadOnlySpan<string>)["filament_map", "filament_settings_id", "filament_colour"])
        {
            if (c.TryGet(key, out string text) && NativeOptionCodec.TryGetItems(key, text, out string[] items) && items.Length > 0)
            {
                n = items.Length;
                break;
            }
        }

        if (n < 1)
        {
            return null;
        }

        var colours = new List<string>(n);
        if (c.TryGet("filament_colour", out string fc) && NativeOptionCodec.TryGetItems("filament_colour", fc, out string[] fcItems))
        {
            colours.AddRange(fcItems.Take(n));
        }

        while (colours.Count < n)
        {
            colours.Add("#26A69A");
        }

        var auto = new MixedFilamentManager();
        auto.ClearCustomEntries();
        auto.AutoGenerate(colours, true);
        auto.LoadCustomEntries(Definitions(c), colours);
        return (auto, n);
    }

    /// <summary>保存时写进文件的混色定义（D-MIX-008 §4）：<paramref name="mix"/> 开着宿主开关且物理耗材不少于 2 个时，把全部行（含没动过的自动行）写进 <paramref name="target"/> 的
    /// <c>mixed_filament_definitions</c>，否则原样返回 <paramref name="target"/>。不加开关键。〔原版侧栏同步 2.4.1 Plater.cpp 7397–7427（Lix 3bd21e04 Plater.cpp 9590–9619）：
    /// auto_generate → clear_custom_entries → load_custom_entries，num_physical &gt;= 2 时 serialize_custom_entries（MixedFilament.cpp 2328–2366）写进工程配置，随工程保存。〕</summary>
    public static SessionConfig WithAutoRows(SessionConfig target, SessionConfig mix)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(mix);
        return AutoTable(mix) is { Physical: >= 2 } auto ? WithDefinitions(target, auto.Table.SerializeCustomEntries()) : target;
    }

    /// <summary>对象 / 部件 / 高度范围 <c>extruder</c> 的上限：<see cref="MaterialCount"/>（物理槽加启用的混色行，虚拟号接在物理号之后）。定义读不出时退回声明的耗材槽数。</summary>
    public static int FilamentIdLimit(SessionConfig c)
    {
        try
        {
            return MaterialCount(c);
        }
        catch (MixedFilamentException)
        {
            return c.DeclaredSlots;
        }
    }

    private static SessionConfig WithDefinitions(SessionConfig c, string defs) =>
        c.With("mixed_filament_definitions", NativeOptionCodec.BuildVector("mixed_filament_definitions", [defs]));

    /// <summary><c>bridge_mixed_manager</c>：只为持久化的自动行补上配对模板（不调 auto_generate），按原版读入；行数须与定义行数相同且不超过 60，写回须与原串逐字相同；逐行校验、材料类型一致、稳定标识非零且不重复。宿主开关
    /// <c>u1tco_auto_generate_gradients</c> 开时改照原版 GUI：先 <c>auto_generate</c> 生成 C(4, 2) 配对行再读入，定义串里没有的配对行追加在末尾，所以写回须以原串开头。</summary>
    private static MixedFilamentManager Manager(SessionConfig c)
    {
        List<string> colors = Colors(c);
        var m = new MixedFilamentManager();
        string d = Definitions(c);
        if (SceneValidation.AutoGenerateOn(c))
        {
            if (d.Length > 262144)
            {
                throw new MixedFilamentException("Mixed definitions exceed byte budget");
            }

            m.AutoGenerate(colors, true);
            m.LoadCustomEntries(d, colors);
            int defined = d.Length == 0 ? 0 : 1 + d.Count(ch => ch == ';');
            string serialized = m.SerializeCustomEntries();
            if (m.MixedFilaments.Count > 60 || m.MixedFilaments.Count < defined
                || (d.Length > 0 && !(string.Equals(serialized, d, StringComparison.Ordinal) || serialized.StartsWith(d + ";", StringComparison.Ordinal))))
            {
                throw new MixedFilamentException("Mixed definitions need lossless native canonical form; editing legacy or unknown fields is refused");
            }
        }
        else if (d.Length > 0)
        {
            if (d.Length > 262144)
            {
                throw new MixedFilamentException("Mixed definitions exceed byte budget");
            }

            var pairs = new HashSet<(uint, uint)>();
            foreach (string row in d.Split(';'))
            {
                var fields = new uint[4];
                int at = 0;
                for (int n = 0; n < 4; n++)
                {
                    if (at > row.Length)
                    {
                        throw new MixedFilamentException("Invalid mixed row prefix");
                    }

                    int stop = row.IndexOf(',', at);
                    if (stop < 0)
                    {
                        stop = row.Length;
                    }

                    // std::from_chars(unsigned)：只收十进制数字，整段须读完。
                    if (!FromChars(row.AsSpan(at, Math.Max(0, stop - at)), out fields[n]))
                    {
                        throw new MixedFilamentException("Invalid mixed row prefix");
                    }

                    at = stop + 1;
                }

                if (fields[3] == 0 && pairs.Add((fields[0], fields[1])))
                {
                    m.MixedFilaments.Add(new MixedFilament { ComponentA = fields[0], ComponentB = fields[1], Custom = false, OriginAuto = true });
                }
            }

            m.LoadCustomEntries(d, colors);
            int rows = 1 + d.Count(ch => ch == ';');
            if (rows > 60 || m.MixedFilaments.Count != rows)
            {
                throw new MixedFilamentException("Unknown or invalid mixed definition rows; original state retained");
            }

            if (!string.Equals(m.SerializeCustomEntries(), d, StringComparison.Ordinal))
            {
                throw new MixedFilamentException("Mixed definitions need lossless native canonical form; editing legacy or unknown fields is refused");
            }
        }
        else
        {
            m.MixedFilaments.Clear();
        }

        var ids = new HashSet<ulong>();
        string[]? types = c.TryGet("filament_type", out string t) && NativeOptionCodec.TryGetItems("filament_type", t, out string[] ty) && ty.Length > 0 ? ty : null;
        foreach (MixedFilament r in m.MixedFilaments)
        {
            Validate(r);
            if (types is not null)
            {
                var components = new StringBuilder();
                components.Append(r.ComponentA.ToString(CultureInfo.InvariantCulture)).Append(',').Append(r.ComponentB.ToString(CultureInfo.InvariantCulture));
                foreach (uint id in MixedFilamentManager.DecodeGradientComponentIds(r.GradientComponentIds, Physical))
                {
                    components.Append(',').Append(id.ToString(CultureInfo.InvariantCulture));
                }

                foreach (uint id in PatternSources(r))
                {
                    components.Append(',').Append(id.ToString(CultureInfo.InvariantCulture));
                }

                List<string> materials = [.. types];
                if (materials.Count == 1)
                {
                    materials = [.. Enumerable.Repeat(materials[0], Physical)];
                }

                if (FilamentMixer.CheckMixedFilamentTypeConsistency([true], [components.ToString()], materials).Count != 0)
                {
                    throw new MixedFilamentException("Native mixed recipe material types are incompatible");
                }
            }

            if (r.StableId == 0 || !ids.Add(r.StableId))
            {
                throw new MixedFilamentException("Invalid or duplicate mixed stable identity");
            }
        }

        m.RefreshDisplayColors(colors);
        return m;
    }

    private static IEnumerable<uint> PatternSources(MixedFilament r)
    {
        foreach (string g in MixedFilamentManager.SplitPatternGroups(r.ManualPattern))
        {
            foreach (string token in MixedFilamentManager.SplitPatternGroupToTokens(g, Physical))
            {
                yield return MixedFilamentManager.PhysicalFilamentFromToken(token, r, Physical);
            }
        }
    }

    /// <summary><c>bridge_mixed_validate</c>：物理来源、比例、模式、渐变与表面偏置在原版界限内；模式序列与渐变来源只指向物理耗材。</summary>
    private static void Validate(MixedFilament r)
    {
        if (r.ComponentA < 1 || r.ComponentA > 4 || r.ComponentB < 1 || r.ComponentB > 4 || r.ComponentA == r.ComponentB || r.MixBPercent < 0 || r.MixBPercent > 100
            || r.RatioA < 0 || r.RatioB < 0 || r.RatioA > 1000 || r.RatioB > 1000 || (r.RatioA + r.RatioB) == 0 || r.UiMode < -1 || r.UiMode > 3
            || r.DistributionMode < 0 || r.DistributionMode > 2 || r.LocalZMaxSublayers < 0 || r.LocalZMaxSublayers > 10000)
        {
            throw new MixedFilamentException("Mixed recipe has invalid physical sources, ratios or mode");
        }

        if (r.PointillismAllFilaments || r.DistributionMode == (int)MixedDistributionMode.SameLayerPointillisme)
        {
            throw new MixedFilamentException("This native engine normalizes retired pointillism recipes; lossless editing is unsupported");
        }

        foreach (float v in (ReadOnlySpan<float>)[r.GradientStart, r.GradientEnd, r.ComponentASurfaceOffset, r.ComponentBSurfaceOffset])
        {
            if (!float.IsFinite(v))
            {
                throw new MixedFilamentException("Mixed recipe contains a nonfinite number");
            }
        }

        float max = MixedFilamentManager.MaxComponentSurfaceOffsetMm();
        if (r.GradientStart < 0.1f || r.GradientStart > 0.9f || r.GradientEnd < 0.1f || r.GradientEnd > 0.9f
            || Math.Abs(r.ComponentASurfaceOffset) > max || Math.Abs(r.ComponentBSurfaceOffset) > max)
        {
            throw new MixedFilamentException("Mixed gradient or surface offset outside native limits");
        }

        if (r.ManualPattern.Length > 8192 || r.GradientComponentIds.Length > 128 || r.GradientComponentWeights.Length > 128)
        {
            throw new MixedFilamentException("Mixed pattern exceeds limits");
        }

        if (r.ManualPattern.Length > 0)
        {
            string p = MixedFilamentManager.NormalizeManualPattern(r.ManualPattern);
            if (p.Length == 0)
            {
                throw new MixedFilamentException("Invalid mixed cycle pattern");
            }

            foreach (string g in MixedFilamentManager.SplitPatternGroups(p))
            {
                foreach (string token in MixedFilamentManager.SplitPatternGroupToTokens(g, Physical))
                {
                    uint id = MixedFilamentManager.PhysicalFilamentFromToken(token, r, Physical);
                    if (id < 1 || id > 4)
                    {
                        throw new MixedFilamentException("Mixed cycle references a nonphysical source");
                    }
                }
            }
        }

        List<uint> gradientIds = MixedFilamentManager.DecodeGradientComponentIds(r.GradientComponentIds, Physical);
        if (r.GradientComponentIds.Length > 0 && gradientIds.Count == 0)
        {
            throw new MixedFilamentException("Invalid gradient sources");
        }

        string w = r.GradientComponentWeights;
        if (w.Length > 0)
        {
            if (w[^1] == '/')
            {
                throw new MixedFilamentException("Invalid gradient weight separator");
            }

            int count = 0, begin = 0, total = 0;
            while (begin < w.Length)
            {
                int end = w.IndexOf('/', begin);
                if (end < 0)
                {
                    end = w.Length;
                }

                // std::from_chars(int)：可带负号，整段须读完；0–100。
                if (!int.TryParse(w.AsSpan(begin, end - begin), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int weight)
                    || (end > begin && w[begin] == '+') || weight < 0 || weight > 100)
                {
                    throw new MixedFilamentException("Invalid gradient component weight");
                }

                total += weight;
                count++;
                begin = end + 1;
            }

            if (count != gradientIds.Count || total != 100)
            {
                throw new MixedFilamentException("Gradient weights must align with physical sources and sum to 100");
            }
        }
    }

    /// <summary><c>bridge_mixed_legacy_auto</c>：有定义且其中有非自定义行；宿主开关 <c>u1tco_auto_generate_gradients</c> 开时不算。</summary>
    private static bool LegacyAuto(SessionConfig c) =>
        !SceneValidation.AutoGenerateOn(c) && Definitions(c).Length > 0 && Manager(c).MixedFilaments.Any(r => !r.Custom);

    // ---- 模型引用 ----

    /// <summary>
    /// <c>bridge_mixed_used</c>：对象 / 部件配置中引用的虚拟耗材号（&gt; 4），以及多色涂色用到的状态 ≥ 5。
    /// 原版另扫高度范围配置，会话不承载高度范围（已登记差异）。
    /// </summary>
    internal static SortedSet<int> Used(ImmutableArray<DocumentObject> objects)
    {
        var ids = new SortedSet<int>();
        foreach (DocumentObject o in objects)
        {
            Scan(o.Config, ids);
            foreach (DocumentDecal d in o.Decals.IsDefault ? [] : o.Decals)
            {
                foreach (DecalGroup g in d.Groups.IsDefault ? [] : d.Groups)
                {
                    if (g.Filament > 4)
                    {
                        ids.Add(g.Filament);
                    }
                }
            }

            foreach (DocumentVolume v in o.Volumes)
            {
                Scan(v.Config, ids);
                // 被贴花着色的零件，基础涂色里的引用同样算使用：贴花删除或移动后它会重新显示。
                foreach (ImmutableArray<string?> paint in (ReadOnlySpan<ImmutableArray<string?>>)[v.PaintColor, v.BasePaintColor])
                {
                    if (paint.IsDefaultOrEmpty)
                    {
                        continue;
                    }

                    var states = new SortedSet<int>();
                    foreach (string? s in paint)
                    {
                        if (!string.IsNullOrEmpty(s))
                        {
                            PaintStates.Collect(s, states);
                        }
                    }

                    foreach (int st in states)
                    {
                        if (st >= 5)
                        {
                            ids.Add(st);
                        }
                    }
                }
            }
        }

        return ids;

        static void Scan(ImmutableSortedDictionary<string, string> cfg, SortedSet<int> ids)
        {
            foreach (string key in MaterialKeys)
            {
                if (OwnInt(cfg, key) is int v && v > 4)
                {
                    ids.Add(v);
                }
            }
        }
    }

    private static int? OwnInt(ImmutableSortedDictionary<string, string> cfg, string key) =>
        cfg.TryGetValue(key, out string? s) && int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v) ? v : null;

    private static int? GlobalInt(SessionConfig c, string key) =>
        c.TryGet(key, out string s) && int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v) ? v : null;

    /// <summary><c>bridge_mixed_remap</c>：按 <paramref name="slots"/>（0 基 旧槽 → 新槽）改对象 / 部件的 <c>extruder</c> 与多色涂色状态〔Lix
    /// <c>remap_model_filament_slots</c>〕；按特征的耗材覆盖值指向要移动的槽时拒绝；显式 0（继承）的部件保持 0。</summary>
    internal static ImmutableArray<DocumentObject> Remap(ImmutableArray<DocumentObject> objects, SortedDictionary<int, int> slots, DocumentState s)
    {
        foreach (DocumentObject o in objects)
        {
            Reject(o.Config, slots);
            foreach (DocumentVolume v in o.Volumes)
            {
                Reject(v.Config, slots);
            }
        }

        if (slots.Count > 0 && HasRanges(s, objects))
        {
            throw new MixedFilamentException("Material remapping cannot preserve layer-range or per-feature material overrides; clear these overrides first");
        }

        if (slots.Count == 0)
        {
            return objects;
        }

        var oneBased = new SortedDictionary<int, int>();
        foreach (KeyValuePair<int, int> kv in slots)
        {
            oneBased[kv.Key + 1] = kv.Value + 1;
        }

        ImmutableArray<DocumentObject>.Builder b = objects.ToBuilder();
        for (int i = 0; i < b.Count; i++)
        {
            DocumentObject o = b[i];
            ImmutableArray<DocumentVolume>.Builder vb = o.Volumes.ToBuilder();
            for (int k = 0; k < vb.Count; k++)
            {
                DocumentVolume v = vb[k];
                bool inherit = OwnInt(v.Config, "extruder") == 0;
                (ImmutableSortedDictionary<string, string> cfg, ImmutableSortedDictionary<string, string> exact) = RemapExtruder(v.Config, v.Exact, oneBased);
                if (inherit)
                {
                    cfg = cfg.SetItem("extruder", "0");
                    exact = exact.Remove("extruder");
                }

                // 派生零件的配置照改（用户数据），涂色由贴花决定、不改。被贴花着色的零件改基础涂色，有效涂色由贴花刷新重算。
                vb[k] = v.Derived is not null ? v with { Config = cfg, Exact = exact }
                    : !v.BasePaintColor.IsDefaultOrEmpty ? v with { Config = cfg, Exact = exact, BasePaintColor = PaintStates.Remap(v.BasePaintColor, oneBased) }
                    : v with { Config = cfg, Exact = exact, PaintColor = PaintStates.Remap(v.PaintColor, oneBased) };
            }

            (ImmutableSortedDictionary<string, string> oc, ImmutableSortedDictionary<string, string> oe) = RemapExtruder(o.Config, o.Exact, oneBased);
            ImmutableArray<DocumentDecal> decals = DecalGuards.RemapFilaments(o.Decals, f => oneBased.TryGetValue(f, out int to) ? to : f);
            b[i] = o with { Config = oc, Exact = oe, Volumes = vb.ToImmutable(), Decals = decals };
        }

        return b.ToImmutable();

        static void Reject(ImmutableSortedDictionary<string, string> cfg, SortedDictionary<int, int> slots)
        {
            foreach (string key in MaterialKeys)
            {
                if (key != "extruder" && OwnInt(cfg, key) is int v && v > 0 && slots.ContainsKey(v - 1))
                {
                    throw new MixedFilamentException("Material remapping cannot preserve layer-range or per-feature material overrides; clear these overrides first");
                }
            }
        }
    }

    /// <summary>有 extruder 时：0 视同 1（原版"继承 / 首耗材"哨兵），在表中则改为新槽。</summary>
    private static (ImmutableSortedDictionary<string, string>, ImmutableSortedDictionary<string, string>) RemapExtruder(
        ImmutableSortedDictionary<string, string> cfg, ImmutableSortedDictionary<string, string> exact, SortedDictionary<int, int> oneBased)
    {
        if (OwnInt(cfg, "extruder") is not int e)
        {
            return (cfg, exact);
        }

        int key = e == 0 ? 1 : e;
        return oneBased.TryGetValue(key, out int to)
            ? (cfg.SetItem("extruder", to.ToString(CultureInfo.InvariantCulture)), exact.Remove("extruder"))
            : (cfg, exact);
    }

    /// <summary>有对象带高度范围（按原版的保守做法：有高度范围时不重映射）。会话的高度范围直接看；未解析的对象照旧看源包。</summary>
    private static bool HasRanges(DocumentState s, ImmutableArray<DocumentObject> objects)
    {
        foreach (DocumentObject o in objects)
        {
            if (o.LayerRanges is { IsEmpty: false })
            {
                return true;
            }
        }

        if (s.Source is not { } src)
        {
            return false;
        }

        var map = new SortedDictionary<int, int>();
        foreach (DocumentObject o in objects)
        {
            if (o.SourceObject > 0 && o.LayerRanges is null)
            {
                map[o.SourceObject] = o.SourceObject;
            }
        }

        if (map.Count == 0)
        {
            return false;
        }

        try
        {
            return SourcePackage.Open(src).TryRead("Metadata/layer_config_ranges.xml", out byte[] bytes) && ProjectArtefactParts.RemapXml(bytes, map) is not null;
        }
        catch (Exception e) when (e is ThreeMfWriteException or IOException or UnauthorizedAccessException)
        {
            throw new MixedFilamentException("The source 3MF changed or cannot be read.");
        }
    }

    // ---------------------------------------------------------------- 编辑

    private static void EditFieldsCheck(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object)
        {
            throw new MixedFilamentException("Edit must be an object");
        }

        foreach (JsonProperty p in e.EnumerateObject())
        {
            if (Array.IndexOf(EditFields, p.Name) < 0)
            {
                throw new MixedFilamentException("Unknown mixed edit field");
            }
        }
    }

    /// <summary><c>bridge_mixed_edit</c>：upsert（含按目标色配方）、remap、delete。返回新配置与模型（remap 只改模型）。</summary>
    private static (SessionConfig, ImmutableArray<DocumentObject>) Edit(
        SessionConfig c, ImmutableArray<DocumentObject> m, JsonElement e, DocumentState s, SortedSet<int> affected)
    {
        EditFieldsCheck(e);
        foreach (string key in (ReadOnlySpan<string>)["wall_filament", "sparse_infill_filament", "solid_infill_filament", "support_filament", "support_interface_filament"])
        {
            if (GlobalInt(c, key) is int v && v > 4)
            {
                throw new MixedFilamentException("Shared mixed edits cannot preserve global per-feature virtual material overrides; clear these overrides first");
            }
        }

        MixedFilamentManager manager = Manager(c);
        SortedSet<int> used = Used(m);
        string operation = Str(e, "operation");
        ulong stable = e.TryGetProperty("stableId", out JsonElement st) ? U64(st) : 0;
        MixedFilament r = new();
        if (operation == "upsert")
        {
            r = Decode(Get(e, "recipe"));
            if (stable != 0 && r.StableId != 0 && stable != r.StableId)
            {
                throw new MixedFilamentException("Conflicting stable identities");
            }

            if (stable == 0)
            {
                stable = r.StableId;
            }

            if (e.TryGetProperty("targetColor", out JsonElement tc) && tc.ValueKind != JsonValueKind.Null)
            {
                TargetColor(c, e, tc, r);
            }

            Validate(r);
            if (r.ManualPattern.Length > 0)
            {
                r.MixBPercent = MixedFilamentManager.MixPercentFromManualPattern(r.ManualPattern);
            }
        }
        else if (operation == "remap")
        {
            JsonElement assignments = Get(e, "sourceAssignments");
            int count = assignments.ValueKind == JsonValueKind.Object ? assignments.EnumerateObject().Count() : 0;
            if (count == 0 || count > 255)
            {
                throw new MixedFilamentException("Source assignments require a bounded nonempty map");
            }

            var map = new SortedDictionary<int, int>();
            foreach (JsonProperty p in assignments.EnumerateObject())
            {
                if (!FromChars(p.Name, out uint su) || su < 1 || su > 255 || p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out int target))
                {
                    throw new MixedFilamentException("Invalid source material identity");
                }

                int source = (int)su;
                if (target < 1 || target > 255 || (target > 4 && manager.MixedFilamentFromId((uint)target, Physical) is null))
                {
                    throw new MixedFilamentException("Mapping target is not an available physical or virtual material");
                }

                if (source != target)
                {
                    map.TryAdd(source - 1, target - 1);
                }

                affected.Add(source);
            }

            if (map.ContainsKey(0))
            {
                ImmutableArray<DocumentObject>.Builder ob = m.ToBuilder();
                for (int i = 0; i < ob.Count; i++)
                {
                    if (!ob[i].Config.ContainsKey("extruder"))
                    {
                        ob[i] = ob[i] with { Config = ob[i].Config.SetItem("extruder", "1") };
                    }
                }

                m = ob.ToImmutable();
            }

            m = Remap(m, map, s);
            _ = State(c, m);
            return (c, m);
        }
        else if (operation != "delete")
        {
            throw new MixedFilamentException("Unknown mixed edit operation");
        }

        List<MixedFilament> rows = manager.MixedFilaments;
        int found = rows.FindIndex(x => x.StableId == stable);
        if (stable != 0 && found < 0)
        {
            throw new MixedFilamentException("Unknown mixed stable identity");
        }

        if (operation == "delete" && stable == 0)
        {
            throw new MixedFilamentException("Delete requires stable identity");
        }

        if (found >= 0)
        {
            int vid = 5;
            for (int i = 0; i < found; i++)
            {
                if (rows[i].Enabled && !rows[i].Deleted)
                {
                    vid++;
                }
            }

            affected.Add(vid);

            // 删去启用中的行会让其后的号前移：拒绝仍引用它的；其余引用照原版的状态表搬移。
            bool oldActive = rows[found].Enabled && !rows[found].Deleted;
            bool newActive = operation != "delete" && r.Enabled && !r.Deleted;
            if (!oldActive && operation == "delete")
            {
                throw new MixedFilamentException("Recipe is already deleted or disabled");
            }

            if (!oldActive && newActive)
            {
                var insertions = new SortedDictionary<int, int>();
                for (int id = vid; id <= manager.TotalFilaments(Physical); id++)
                {
                    insertions.TryAdd(id - 1, id);
                }

                m = Remap(m, insertions, s);
            }

            if (oldActive && !newActive)
            {
                if (used.Contains(vid))
                {
                    throw new MixedFilamentException("Recipe is still assigned or painted; remap its references before deleting");
                }

                uint[] deletion = MixedFilamentManager.BuildMixedDeletionPaintingRemap(Physical, manager.TotalFilaments(Physical), [(uint)vid]);
                var relocations = new SortedDictionary<int, int>();
                for (int id = 5; id < deletion.Length; id++)
                {
                    if (id != vid && deletion[id] != id)
                    {
                        relocations.TryAdd(id - 1, (int)deletion[id] - 1);
                    }
                }

                m = Remap(m, relocations, s);
            }

            if (operation == "delete")
            {
                rows[found].Deleted = true;
                rows[found].Enabled = false;
            }
            else
            {
                r.StableId = stable;
                r.Custom = rows[found].Custom;
                r.OriginAuto = rows[found].OriginAuto;
                rows[found] = r;
            }
        }
        else
        {
            if (rows.Count >= 60)
            {
                throw new MixedFilamentException("Mixed recipe capacity reached");
            }

            ulong next = 1;
            foreach (MixedFilament x in rows)
            {
                if (x.StableId == ulong.MaxValue)
                {
                    throw new MixedFilamentException("Mixed identity exhausted");
                }

                next = Math.Max(next, x.StableId + 1);
            }

            r.StableId = next;
            r.Custom = true;
            r.OriginAuto = false;
            rows.Add(r);
        }

        manager.RefreshDisplayColors(Colors(c));
        SessionConfig result = WithDefinitions(c, manager.SerializeCustomEntries());
        if (State(result, m).Length > 2097152)
        {
            throw new MixedFilamentException("Mixed state exceeds response budget");
        }

        return (result, m);
    }

    /// <summary>
    /// 匹配模式的配方搜索：缺省照官方 Snapmaker Orca 2.4.1（<see cref="ColorMatchRecipe"/>，D-MIX-007）；
    /// 环境变量 <c>SLICERNET_COLOR_MATCH=lix</c> 或测试置 true 时退回旧的 Lix 翻译（<see cref="ColorDecomposeRecipe"/>），供验证期间对照，界面不显示。
    /// </summary>
    internal static bool UseLixColorMatch { get; set; } =
        string.Equals(Environment.GetEnvironmentVariable("SLICERNET_COLOR_MATCH"), "lix", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 按目标色配方〔<c>bridge_mixed_edit</c> upsert 的 targetColor 分支〕：清模式、渐变，比例 1:1，再按匹配结果写行。
    /// 最低混色比例 0..50（官方匹配面板滑块 0–50，0 与 1 的搜索相同）。
    /// </summary>
    private static void TargetColor(SessionConfig c, JsonElement e, JsonElement tc, MixedFilament r)
    {
        if (tc.ValueKind != JsonValueKind.String || !ColorDecomposeRecipe.HexToRgb(tc.GetString()!, out ColorDecomposeRgb rgb))
        {
            throw new MixedFilamentException("Invalid target colour");
        }

        int minimum = 10;
        if (e.TryGetProperty("minimumMixPercent", out JsonElement mp))
        {
            if (mp.ValueKind != JsonValueKind.Number || !mp.TryGetInt32(out minimum))
            {
                throw new MixedFilamentException("Minimum mixture must be 0..50");
            }
        }

        if (minimum < 0 || minimum > 50)
        {
            throw new MixedFilamentException("Minimum mixture must be 0..50");
        }

        r.ManualPattern = string.Empty;
        r.GradientComponentIds = string.Empty;
        r.GradientComponentWeights = string.Empty;
        r.GradientEnabled = false;
        r.RatioA = 1;
        r.RatioB = 1;
        List<string> colors = Colors(c);
        string[]? types = c.TryGet("filament_type", out string t) && NativeOptionCodec.TryGetItems("filament_type", t, out string[] ty) && ty.Length > 0 ? ty : null;
        if (UseLixColorMatch)
        {
            TargetColorLix(colors, types, rgb, Math.Max(1, minimum), r);
            return;
        }

        // 类型照原版逐槽取（取所选预设的 filament_type）；取不到的槽为 null，兼容判断时跳过。
        var physicalColors = new List<string>(Physical);
        var physicalTypes = new List<string?>(Physical);
        for (int i = 0; i < Physical; i++)
        {
            physicalColors.Add(colors[i]);
            physicalTypes.Add(types is not null && i < types.Length ? types[i] : null);
        }

        ColorMatchRecipeResult matched = ColorMatchRecipe.BuildBest(physicalColors, physicalTypes, rgb, minimum);
        if (!matched.Valid)
        {
            throw new MixedFilamentException("Native matching found no mixed recipe");
        }

        ApplyMatchedRecipe(matched, r);
    }

    /// <summary>
    /// 匹配结果写入行，照官方混色对话框匹配模式的保存〔Snapmaker Orca 2.4.1 MixedFilamentDialog.cpp 1224–1260 取配方权重按大到小排
    /// （相等者保持耗材号次序）、3309–3345 <c>MODE_MATCH</c>〕：二色 A 为占比大者、B 为占比小者，mixBPercent = B × 100 / 总和（整除），
    /// 模式 Simple，渐变来源记两个号、无权重；三色按占比从大到小记来源与权重，模式 LayerCycle，mixBPercent 50。
    /// </summary>
    private static void ApplyMatchedRecipe(ColorMatchRecipeResult matched, MixedFilament r)
    {
        int[] weights = matched.ExpandWeights(Physical);
        var sorted = new List<(int Index, int Weight)>();
        for (int i = 0; i < weights.Length; ++i)
        {
            if (weights[i] > 0)
            {
                sorted.Add((i, weights[i]));
            }
        }

        // 原版 std::sort（≤ 32 个元素为插入排序，相等者不换位）。
        List<(int Index, int Weight)> ordered = [.. sorted.OrderByDescending(s => s.Weight)];
        if (ordered.Count < 2)
        {
            throw new MixedFilamentException("Native matching found no mixed recipe");
        }

        r.UiMode = 2;
        r.DistributionMode = (int)MixedDistributionMode.Simple;
        r.ComponentA = (uint)(ordered[0].Index + 1);
        r.ComponentB = (uint)(ordered[1].Index + 1);
        if (ordered.Count >= 3)
        {
            int total = ordered[0].Weight + ordered[1].Weight + ordered[2].Weight;
            double wx = ordered[0].Weight / (double)total, wy = ordered[1].Weight / (double)total;
            int w0 = (int)((wx * 100) + 0.5);
            int w1 = (int)((wy * 100) + 0.5);
            int w2 = Math.Max(0, 100 - w0 - w1);
            var ids = new List<uint>(3);
            var parts = new List<string>(3);
            foreach ((int index, int w) in (ReadOnlySpan<(int, int)>)[(ordered[0].Index, w0), (ordered[1].Index, w1), (ordered[2].Index, w2)])
            {
                if (w > 0)
                {
                    ids.Add((uint)(index + 1));
                    parts.Add(w.ToString(CultureInfo.InvariantCulture));
                }
            }

            r.GradientComponentIds = MixedFilamentManager.EncodeGradientComponentIds(ids);
            r.GradientComponentWeights = string.Join('/', parts);
            if (ids.Count >= 3)
            {
                r.DistributionMode = (int)MixedDistributionMode.LayerCycle;
                r.MixBPercent = 50;
            }
            else if (ids.Count == 2)
            {
                int totalW = w0 + w1 + w2;
                r.MixBPercent = totalW > 0 ? 100 * (w1 > 0 ? w1 : w2) / totalW : 50;
            }
        }
        else
        {
            int pairTotal = ordered[0].Weight + ordered[1].Weight;
            r.MixBPercent = Math.Clamp(pairTotal > 0 ? ordered[1].Weight * 100 / pairTotal : 50, 0, 100);
            r.GradientComponentIds = MixedFilamentManager.EncodeGradientComponentIds([r.ComponentA, r.ComponentB]);
            r.GradientComponentWeights = string.Empty;
        }
    }

    /// <summary>
    /// 旧路径：Lix <c>recommend_from_physical_filaments</c> 的翻译，只在各分量不低于最小百分比的比例中找；两个分量为 Simple，多于两个为 LayerCycle 加渐变来源与权重。
    /// 官方路径验证后删除（负责人 11-21 "旧代码验证前保留可切换"）。
    /// </summary>
    private static void TargetColorLix(List<string> colors, string[]? types, ColorDecomposeRgb rgb, int minimum, MixedFilament r)
    {
        var physical = new List<ColorDecomposePhysicalFilament>();
        for (int i = 0; i < Physical; i++)
        {
            physical.Add(new ColorDecomposePhysicalFilament(colors[i], string.Empty, types is null ? string.Empty : types[Math.Min(i, types.Length - 1)], false, (uint)(i + 1)));
        }

        ColorDecomposeRecipeResult matched = ColorDecomposeRecipe.RecommendFromPhysicalFilaments(rgb, physical, string.Empty, minimum);
        if (!matched.Valid || matched.Components.Count < 2)
        {
            throw new MixedFilamentException("Native matching found no mixed recipe");
        }

        var components = new List<uint>();
        var weights = new List<int>();
        foreach (ColorDecomposeRecipeComponent part in matched.Components)
        {
            if (part.Ratio < minimum)
            {
                throw new MixedFilamentException("Native match falls below minimum component percentage");
            }

            components.Add(part.FilamentIndex);
            weights.Add(part.Ratio);
        }

        r.ComponentA = components[0];
        r.ComponentB = components[1];
        r.MixBPercent = weights[1];
        r.UiMode = 2;
        r.DistributionMode = (int)MixedDistributionMode.Simple;
        if (components.Count > 2)
        {
            r.DistributionMode = (int)MixedDistributionMode.LayerCycle;
            r.MixBPercent = 50;
            r.GradientComponentIds = MixedFilamentManager.EncodeGradientComponentIds(components);
            r.GradientComponentWeights = string.Join('/', weights.Select(w => w.ToString(CultureInfo.InvariantCulture)));
        }
    }

    /// <summary><c>bridge_mixed_decode</c>：只收行字段；给了的字段按类型取（类型不符即拒），其余取缺省；再校验。</summary>
    private static MixedFilament Decode(JsonElement j)
    {
        if (j.ValueKind != JsonValueKind.Object)
        {
            throw new MixedFilamentException("Recipe must be an object");
        }

        var r = new MixedFilament();
        foreach (JsonProperty p in j.EnumerateObject())
        {
            JsonElement v = p.Value;
            switch (p.Name)
            {
                case "stableId": r.StableId = U64(v); break;
                case "componentA": r.ComponentA = U32(v); break;
                case "componentB": r.ComponentB = U32(v); break;
                case "ratioA": r.RatioA = I32(v); break;
                case "ratioB": r.RatioB = I32(v); break;
                case "mixBPercent": r.MixBPercent = I32(v); break;
                case "manualPattern": r.ManualPattern = Text(v); break;
                case "gradientComponentIds": r.GradientComponentIds = Text(v); break;
                case "gradientComponentWeights": r.GradientComponentWeights = Text(v); break;
                case "distributionMode": r.DistributionMode = I32(v); break;
                case "localZMaxSublayers": r.LocalZMaxSublayers = I32(v); break;
                case "gradientEnabled": r.GradientEnabled = Bool(v); break;
                case "gradientStart": r.GradientStart = F32(v); break;
                case "gradientEnd": r.GradientEnd = F32(v); break;
                case "componentASurfaceOffset": r.ComponentASurfaceOffset = F32(v); break;
                case "componentBSurfaceOffset": r.ComponentBSurfaceOffset = F32(v); break;
                case "enabled": r.Enabled = Bool(v); break;
                case "deleted": r.Deleted = Bool(v); break;
                case "custom": r.Custom = Bool(v); break;
                case "originAuto": r.OriginAuto = Bool(v); break;
                case "uiMode": r.UiMode = I32(v); break;
                case "pointillismAllFilaments": r.PointillismAllFilaments = Bool(v); break;
                case "virtualId" or "displayColor": break; // 行字段，读入时不用（原版 MIX_FIELD 不取）
                default: throw new MixedFilamentException("Unknown recipe field");
            }
        }

        Validate(r);
        return r;
    }

    // ---- 设备配方同步 ----

    /// <summary>同步的选择请求〔<c>bridge_mixed_sync_bundle</c>〕：字段恰为 presets、colors、definitions、assignments；4 个耗材预设与颜色；选择请求换上这些耗材、映射 1–4、体积映射 0，
    /// 工程覆盖值加颜色与配方定义。预设兼容性由重新选择检查。</summary>
    private static (PresetSelectionRequest, string) SyncRequest(PresetSelectionRequest request, string requestJson, JsonElement sync)
    {
        if (sync.ValueKind != JsonValueKind.Object || sync.EnumerateObject().Count() != 4 || !sync.TryGetProperty("presets", out JsonElement pr)
            || !sync.TryGetProperty("colors", out JsonElement co) || !sync.TryGetProperty("definitions", out JsonElement de) || !sync.TryGetProperty("assignments", out _))
        {
            throw new MixedFilamentException("Invalid device recipe synchronization fields");
        }

        List<string> presets = Strings(pr);
        List<string> colors = Strings(co);
        string definitions = Text(de);
        if (presets.Count != 4 || colors.Count != 4 || definitions.Length > 262144)
        {
            throw new MixedFilamentException("Device recipes require four physical U1 nozzles and bounded definitions");
        }

        foreach (string color in colors)
        {
            if (!ColorDecomposeRecipe.HexToRgb(color, out _))
            {
                throw new MixedFilamentException("Device filament preset or color is invalid for this printer");
            }
        }

        var overrides = request.ProjectOverrides is { } o ? new Dictionary<string, string>(o, StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal);
        overrides["filament_colour"] = NativeOptionCodec.BuildVector("filament_colour", colors);
        overrides["mixed_filament_definitions"] = NativeOptionCodec.BuildVector("mixed_filament_definitions", [definitions]);
        PresetSelectionRequest next = request with { Filaments = presets, FilamentMaps = [1, 2, 3, 4], FilamentVolumeMaps = [0, 0, 0, 0], ProjectOverrides = overrides };

        System.Text.Json.Nodes.JsonObject json = System.Text.Json.Nodes.JsonNode.Parse(requestJson)?.AsObject() ?? [];
        json["filaments"] = new System.Text.Json.Nodes.JsonArray([.. presets.Select(x => (System.Text.Json.Nodes.JsonNode?)x)]);
        json["filamentMaps"] = new System.Text.Json.Nodes.JsonArray(1, 2, 3, 4);
        json["filamentVolumeMaps"] = new System.Text.Json.Nodes.JsonArray(0, 0, 0, 0);
        var po = new System.Text.Json.Nodes.JsonObject();
        foreach (KeyValuePair<string, string> kv in overrides)
        {
            po[kv.Key] = kv.Value;
        }

        json["projectOverrides"] = po;
        return (next, json.ToJsonString());
    }

    /// <summary>
    /// <c>bridge_mixed_sync_model_config</c>：在原配置上只换耗材预设的键，另换颜色、耗材预设名、映射与配方定义（取重新组合的结果）。
    /// </summary>
    private static SessionConfig SyncModelConfig(SessionConfig before, SessionConfig composed)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        foreach (string key in LixDefaults.KeysOfPresetType("filament"))
        {
            if (composed.TryGet(key, out string v))
            {
                pairs.Add(new(key, v));
            }
        }

        foreach (string key in (ReadOnlySpan<string>)["filament_colour", "filament_settings_id", "filament_map", "filament_volume_map", "filament_nozzle_map", "mixed_filament_definitions"])
        {
            if (composed.TryGet(key, out string v))
            {
                pairs.Add(new(key, v));
            }
        }

        return before.Overlay(pairs);
    }

    /// <summary>
    /// <c>bridge_mixed_sync_remap</c>：每个被引用的旧虚拟号都要有目标；按特征的全局耗材覆盖值要移动时拒绝；再按 remap 编辑。
    /// 原版另改逐层换色 / 换耗材的目标；会话不承载逐层自定义 G-code（已登记差异）。
    /// </summary>
    private static (SessionConfig, ImmutableArray<DocumentObject>) SyncRemap(SessionConfig config, ImmutableArray<DocumentObject> objects, JsonElement sync, DocumentState s)
    {
        JsonElement assignments = sync.GetProperty("assignments");
        if (assignments.ValueKind != JsonValueKind.Object)
        {
            throw new MixedFilamentException("Source assignments require a bounded nonempty map");
        }

        foreach (string key in (ReadOnlySpan<string>)["wall_filament", "sparse_infill_filament", "solid_infill_filament", "support_filament", "support_interface_filament"])
        {
            if (GlobalInt(config, key) is int v && v > 0 && assignments.TryGetProperty(v.ToString(CultureInfo.InvariantCulture), out JsonElement t)
                && (t.ValueKind != JsonValueKind.Number || !t.TryGetInt32(out int to) || to != v))
            {
                throw new MixedFilamentException("Clear global per-feature material overrides before remapping device recipes");
            }
        }

        foreach (int id in Used(objects))
        {
            if (!assignments.TryGetProperty(id.ToString(CultureInfo.InvariantCulture), out _))
            {
                throw new MixedFilamentException("Every source mixed recipe needs a target mapping");
            }
        }

        using var doc = JsonDocument.Parse("{\"operation\":\"remap\",\"sourceAssignments\":" + assignments.GetRawText() + "}");
        return Edit(config, objects, doc.RootElement, s, new SortedSet<int>());
    }

    // ---- 状态 JSON ----

    /// <summary>
    /// <c>bridge_mixed_state</c>：physicalCount、physicalColors、definitions、recipes（全部行，启用者带虚拟号）、usedVirtualIds、configurationUpdates。
    /// 模型引用了未知虚拟号即拒。
    /// </summary>
    private static byte[] State(SessionConfig c, ImmutableArray<DocumentObject> m, string? target = null)
    {
        MixedFilamentManager manager = Manager(c);
        SortedSet<int> used = Used(m);
        foreach (int id in used)
        {
            if (manager.MixedFilamentFromId((uint)id, Physical) is null)
            {
                throw new MixedFilamentException("Model references an unknown virtual filament");
            }
        }

        string defs = manager.SerializeCustomEntries();
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("physicalCount", Physical);
            w.WriteStartArray("physicalColors");
            foreach (string col in Colors(c))
            {
                w.WriteStringValue(col);
            }

            w.WriteEndArray();
            w.WriteString("definitions", defs);
            w.WriteStartArray("recipes");
            int vid = Physical;
            foreach (MixedFilament r in manager.MixedFilaments)
            {
                Row(w, r, r.Enabled && !r.Deleted ? ++vid : 0);
            }

            w.WriteEndArray();
            w.WriteStartArray("usedVirtualIds");
            foreach (int id in used)
            {
                w.WriteNumberValue(id);
            }

            w.WriteEndArray();
            WriteHints(w, c);
            if (target is not null)
            {
                WriteReach(w, c, target);
            }

            w.WriteStartObject("configurationUpdates");
            w.WriteString("mixed_filament_definitions", defs);
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return ms.ToArray();
    }

    /// <summary>本库扩展：每个启用行的侧面提示，按切片侧的逐层分配（<see cref="MixedFilamentManager.ResolvePerimeter"/>，最外圈墙）连续解析 <see cref="MixReach.HintLayers"/> 层。
    /// 开子层拆分（<c>dithering_local_z_mode</c> 非 0）时每层两种料都打，不算逐层交替。</summary>
    private static void WriteHints(Utf8JsonWriter w, SessionConfig c)
    {
        MixedFilamentManager manager = Manager(c);
        (double layer, double lower, double upper) = HintHeights(c);
        int gradientMode = SessionLookup.Number(c, "mixed_filament_gradient_mode", 0) != 0 ? 1 : 0;
        bool advanced = SessionLookup.Number(c, "mixed_filament_advanced_dithering", 0) != 0;
        manager.ApplyGradientSettings(gradientMode, (float)lower, (float)upper, advanced);
        bool split = SessionLookup.Number(c, "dithering_local_z_mode", 0) != 0;
        List<string> colors = Colors(c);
        w.WriteStartArray("hints");
        int vid = Physical;
        foreach (MixedFilament r in manager.MixedFilaments)
        {
            if (!r.Enabled || r.Deleted)
            {
                continue;
            }

            ++vid;
            var sequence = new List<uint>(MixReach.HintLayers);
            for (int i = 0; i < MixReach.HintLayers; i++)
            {
                float z = (float)(layer * (i + 1));
                sequence.Add(manager.ResolvePerimeter((uint)vid, Physical, i, 0, z, (float)layer));
            }

            MixRowHint h = MixReach.RowHint(r.StableId, sequence, colors, split);
            w.WriteStartObject();
            w.WriteNumber("stableId", h.StableId);
            w.WriteNumber("longestRun", h.LongestRun);
            w.WriteBoolean("stripes", h.Stripes);
            w.WriteBoolean("twoComponent", h.TwoComponent);
            w.WriteNumber("lightnessSpread", MixReach.Round(h.LightnessSpread, 1));
            w.WriteBoolean("contrast", h.Contrast);
            w.WriteEndObject();
        }

        w.WriteEndArray();
    }

    /// <summary>本库扩展：预览带目标色时，目标色到已装料可达集合的最近色与建议料。</summary>
    private static void WriteReach(Utf8JsonWriter w, SessionConfig c, string target)
    {
        (double layer, double lower, double upper) = HintHeights(c);
        MixReachResult r = MixReach.Reach(target, Colors(c), layer, lower, upper, SessionLookup.Number(c, "dithering_local_z_mode", 0) != 0);
        w.WriteStartObject("reach");
        w.WriteString("target", r.Target);
        w.WriteBoolean("reachable", r.Reachable);
        w.WriteStartObject("side");
        w.WriteString("color", r.Side.Color);
        w.WriteNumber("deltaE", MixReach.Round(r.Side.DeltaE, 1));
        w.WriteStartArray("parts");
        foreach (MixReachPart part in r.Side.Parts)
        {
            w.WriteStartObject();
            w.WriteNumber("filament", part.Filament);
            w.WriteNumber("layers", part.Layers);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
        w.WriteStartObject("top");
        w.WriteString("color", r.Top.Color);
        w.WriteNumber("deltaE", MixReach.Round(r.Top.DeltaE, 1));
        w.WriteNumber("bottom", r.Top.Bottom);
        w.WriteNumber("top", r.Top.Top);
        w.WriteNumber("topThicknessMm", MixReach.Round(r.Top.TopThicknessMm, 3));
        w.WriteEndObject();
        if (r.Suggestion is { } sg)
        {
            w.WriteStartObject("suggestion");
            w.WriteString("name", sg.Name);
            w.WriteString("color", sg.Color);
            w.WriteNumber("deltaE", MixReach.Round(sg.DeltaE, 1));
            w.WriteBoolean("closeEnough", sg.CloseEnough);
            w.WriteEndObject();
        }
        else
        {
            w.WriteNull("suggestion");
        }

        w.WriteEndObject();
    }

    /// <summary>层高与子层上下界（缺省 0.2 / 0.04 / 0.16，同 <see cref="MixedFilamentSetup"/>）。</summary>
    private static (double Layer, double Lower, double Upper) HintHeights(SessionConfig c)
    {
        double layer = SessionLookup.Number(c, "layer_height", 0.2);
        double lower = Math.Max(0.01, SessionLookup.Number(c, "mixed_filament_height_lower_bound", 0.04));
        double upper = Math.Max(lower, SessionLookup.Number(c, "mixed_filament_height_upper_bound", 0.16));
        return (layer > 0 ? layer : 0.2, lower, upper);
    }

    /// <summary><c>bridge_mixed_row</c>：字段次序同原版（nlohmann 对象按键名排序输出，读方按名取）。</summary>
    private static void Row(Utf8JsonWriter w, MixedFilament r, int vid)
    {
        w.WriteStartObject();
        w.WriteNumber("componentA", r.ComponentA);
        w.WriteNumber("componentASurfaceOffset", (double)r.ComponentASurfaceOffset);
        w.WriteNumber("componentB", r.ComponentB);
        w.WriteNumber("componentBSurfaceOffset", (double)r.ComponentBSurfaceOffset);
        w.WriteBoolean("custom", r.Custom);
        w.WriteBoolean("deleted", r.Deleted);
        w.WriteString("displayColor", r.DisplayColor);
        w.WriteNumber("distributionMode", r.DistributionMode);
        w.WriteBoolean("enabled", r.Enabled);
        w.WriteString("gradientComponentIds", r.GradientComponentIds);
        w.WriteString("gradientComponentWeights", r.GradientComponentWeights);
        w.WriteBoolean("gradientEnabled", r.GradientEnabled);
        w.WriteNumber("gradientEnd", (double)r.GradientEnd);
        w.WriteNumber("gradientStart", (double)r.GradientStart);
        w.WriteNumber("localZMaxSublayers", r.LocalZMaxSublayers);
        w.WriteString("manualPattern", r.ManualPattern);
        w.WriteNumber("mixBPercent", r.MixBPercent);
        w.WriteBoolean("originAuto", r.OriginAuto);
        w.WriteBoolean("pointillismAllFilaments", r.PointillismAllFilaments);
        w.WriteNumber("ratioA", r.RatioA);
        w.WriteNumber("ratioB", r.RatioB);
        w.WriteNumber("stableId", r.StableId);
        w.WriteNumber("uiMode", r.UiMode);
        w.WriteNumber("virtualId", vid);
        w.WriteEndObject();
    }

    // ---- JSON 取值（nlohmann get_to 的类型规则）----

    private static JsonElement Get(JsonElement e, string key) =>
        e.TryGetProperty(key, out JsonElement v) ? v : throw new MixedFilamentException("[json.exception.out_of_range.403] key '" + key + "' not found");

    private static string Str(JsonElement e, string key) => Text(Get(e, key));

    private static string Text(JsonElement v) =>
        v.ValueKind == JsonValueKind.String ? v.GetString()! : throw new MixedFilamentException("[json.exception.type_error.302] type must be string, but is " + Kind(v));

    private static bool Bool(JsonElement v) =>
        v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : throw new MixedFilamentException("[json.exception.type_error.302] type must be boolean, but is " + Kind(v));

    private static List<string> Strings(JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Array)
        {
            throw new MixedFilamentException("[json.exception.type_error.302] type must be array, but is " + Kind(v));
        }

        return [.. v.EnumerateArray().Select(Text)];
    }

    // nlohmann 数值转换：数值类型都可取（浮点截断到整数），非数值即拒。
    private static ulong U64(JsonElement v) =>
        v.ValueKind != JsonValueKind.Number ? throw new MixedFilamentException("[json.exception.type_error.302] type must be number, but is " + Kind(v))
        : v.TryGetUInt64(out ulong u) ? u : v.TryGetInt64(out long l) ? unchecked((ulong)l) : (ulong)v.GetDouble();

    private static uint U32(JsonElement v) => unchecked((uint)U64(v));

    private static int I32(JsonElement v) =>
        v.ValueKind != JsonValueKind.Number ? throw new MixedFilamentException("[json.exception.type_error.302] type must be number, but is " + Kind(v))
        : v.TryGetInt64(out long l) ? unchecked((int)l) : v.TryGetUInt64(out ulong u) ? unchecked((int)u) : (int)v.GetDouble();

    private static float F32(JsonElement v) =>
        v.ValueKind == JsonValueKind.Number ? (float)v.GetDouble() : throw new MixedFilamentException("[json.exception.type_error.302] type must be number, but is " + Kind(v));

    private static string Kind(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Null => "null",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Number => "number",
        JsonValueKind.String => "string",
        JsonValueKind.Array => "array",
        _ => "object",
    };

    /// <summary>std::from_chars（unsigned，十进制）：非空、全为数字、不溢出。</summary>
    private static bool FromChars(ReadOnlySpan<char> s, out uint value)
    {
        value = 0;
        if (s.Length == 0)
        {
            return false;
        }

        foreach (char ch in s)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}

/// <summary>混色适配层的失败（原版 std::invalid_argument），消息原样回给调用方。</summary>
public sealed class MixedFilamentException : Exception
{
    public MixedFilamentException()
    {
    }

    public MixedFilamentException(string message)
        : base(message)
    {
    }

    public MixedFilamentException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
