using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Session;

/// <summary>
/// 文件配置读入时的一条兼容性变更：<see cref="Kind"/> 为 "Replaced"（值读不成，换成缺省）或 "Discarded"（键原版不认，丢弃）。
/// </summary>
/// <summary>导入时改动的一项。<paramref name="Unsupported"/>：本软件不认识的键或读不出的值（较新版本工程的兜底，D-CFG-015 第 3 节），应用据此出提示卡。</summary>
public sealed record CompatibilityChange(string Key, string? OldValue, string? NewValue, string Kind, string? ObjectName = null, string? PartName = null, bool Unsupported = false);

/// <summary>configure 的结果：成功时 <see cref="Config"/> 为新配置；失败时为 null，<see cref="ErrorCode"/> 为 "InvalidArgument" 或 "ConfigurationInvalid"。</summary>
public sealed record ConfigPatchResult(SessionConfig? Config, string ErrorCode, string? Message);

/// <summary>
/// 会话的扁平配置（键 → 原版序列化文本，值一律为规范写法，见 <see cref="NativeOptionCodec"/>）。不可变。对应原版桥接层 Context 的 DynamicPrintConfig：
/// 模型上下文从 FullPrintConfig 全部缺省起步，<c>configure</c> 按键叠入，<c>configuration</c> 按键名字节序整表读出。
/// </summary>
public sealed class SessionConfig
{
    /// <summary>机器校准键：不进配置文档，只经 tco_set_machine_calibration 注入。</summary>
    public const string CalibrationKey = "u1tco_machine_calibration";

    private const string Success = "Success";
    private const string InvalidArgument = "InvalidArgument";
    private const string ConfigurationInvalid = "ConfigurationInvalid";

    /// <summary>每耗材槽一个值的工程数组（不是耗材预设选项）。</summary>
    private static readonly string[] SlotKeys = ["filament_colour", "filament_map", "filament_volume_map", "filament_settings_id", "filament_ids"];

    /// <summary>只作显示 / 输出的槽数组：桌面版工程常写单个值，收 1 个或每槽一个。</summary>
    private static readonly string[] DisplaySlotKeys = ["filament_multi_colors", "filament_colour_type", "filament_multi_colour", "filament_nozzle_map"];

    private readonly ImmutableSortedDictionary<string, string> _map;

    /// <summary>
    /// 原文表：请求或文件给的原文，只收规范写法会丢值的键（<see cref="NativeOptionCodec.KeepsExact"/>）。原版存读入后的 double 与完整向量，
    /// 读出时才按 <c>ostream</c> 缺省 6 位有效数字序列化：对外读出用 <see cref="_map"/>，内部计算（整体校验、场景校验、擦拭塔估算等）读 <see cref="ExactMap"/>。
    /// 某项与 <see cref="_map"/> 的值不再对应（规范写法不同）时作废，不必在每处改值时同步删除。
    /// </summary>
    private readonly ImmutableSortedDictionary<string, string> _exact;

    private SessionConfig(ImmutableSortedDictionary<string, string> map, ImmutableSortedDictionary<string, string>? exact = null)
    {
        _map = map;
        _exact = exact ?? ImmutableSortedDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal);
    }

    /// <summary>FullPrintConfig 全部缺省（缺省值读不成的键不收）。</summary>
    public static SessionConfig Defaults { get; } = BuildDefaults();

    public int Count => _map.Count;

    /// <summary>全部键值，按键名字节序。</summary>
    public IEnumerable<KeyValuePair<string, string>> Entries => _map;

    public bool TryGet(string key, out string value) => _map.TryGetValue(key, out value!);

    /// <summary>全部键值（规范写法）。</summary>
    internal ImmutableSortedDictionary<string, string> Map => _map;

    internal ImmutableSortedDictionary<string, string> ExactMap => NativeOptionCodec.WithExact(_map, _exact);

    /// <summary>键的原值文本：仍有效的原文，否则规范写法。</summary>
    internal bool TryGetExact(string key, out string value)
    {
        if (!_map.TryGetValue(key, out string? canonical))
        {
            value = string.Empty;
            return false;
        }

        value = _exact.TryGetValue(key, out string? raw) && NativeOptionCodec.ExactMatches(key, raw, canonical) ? raw : canonical;
        return true;
    }

    /// <summary>声明的耗材槽数（<c>filament_settings_id</c>，其次 <c>filament_colour</c> 的非空元素个数，否则 1；照 RC2 declared_filament_slots）。</summary>
    internal int DeclaredSlots => DeclaredFilamentSlots(_map);

    /// <summary>耗材数：<c>filament_colour</c> 的元素个数，至少 1。</summary>
    public int FilamentCount => TryGetItems(_map, "filament_colour", out string[] c) && c.Length > 0 ? c.Length : 1;

    /// <summary>configuration 读出：UTF-8 JSON 对象，键按字节序，值为字符串，不含 <see cref="CalibrationKey"/>。转义与 nlohmann::json::dump() 相同（不转非
    /// ASCII；'"'、'\'、\b \f \n \r \t 用短转义，其余控制字符 \u00xx 小写）。</summary>
    public byte[] ToJson() => ToJson(serialized: false);

    /// <summary>同 <see cref="ToJson()"/>；<paramref name="serialized"/> 为 true 时照原版工程读回（<c>config_json</c> 逐键
    /// <c>serialize()</c>）：scalar_when_uniform 键按组合时的项数逐项写（<see cref="Serialized"/>）。</summary>
    public byte[] ToJson(bool serialized)
    {
        ImmutableSortedDictionary<string, string>? exact = serialized ? ExactMap : null;
        var sb = new StringBuilder(_map.Count * 32);
        sb.Append('{');
        bool first = true;
        foreach (KeyValuePair<string, string> kv in _map)
        {
            if (string.Equals(kv.Key, CalibrationKey, StringComparison.Ordinal))
            {
                continue;
            }

            if (!first)
            {
                sb.Append(',');
            }

            first = false;
            AppendJsonString(sb, kv.Key);
            sb.Append(':');
            AppendJsonString(sb, exact is not null ? Serialized(kv.Key, kv.Value, exact.TryGetValue(kv.Key, out string? raw) ? raw : null) : kv.Value);
        }

        sb.Append('}');
        return new UTF8Encoding(false, false).GetBytes(sb.ToString());
    }

    /// <summary>原版 <c>serialize()</c> 的写法：scalar_when_uniform 键（线宽等）的原文有多项、各项规范写法都等于收起后的值时，按项数重复规范值（原版 serialize
    /// 不收成一个值，<c>opt_serialize</c> 才收）；其余为规范写法。</summary>
    internal static string Serialized(string key, string canonical, string? raw)
    {
        if (raw is null || raw == canonical || !NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec) || !spec.ScalarWhenUniform
            || !NativeOptionCodec.TryGetItems(key, raw, out string[] items) || items.Length <= 1)
        {
            return canonical;
        }

        foreach (string item in items)
        {
            if (!NativeOptionCodec.TryCanonicalize(key, item, out string c, out _) || c != canonical)
            {
                return canonical;
            }
        }

        return string.Join(',', System.Linq.Enumerable.Repeat(canonical, items.Length));
    }

    /// <summary>
    /// configure：把 <paramref name="patch"/>（键 → 原版序列化文本）叠到 <paramref name="current"/> 上，全部成功才换入（失败时原配置不变）。键按字节序处理，同名键后者为准。
    /// 依次检查：值须为字符串；<c>inherits</c> / <c>includes</c> 须为空或与当前值相同；校准键拒收；键须为原版选项；值须读得成。随后：改 <c>filament_colour</c> 而未同时给
    /// <c>filament_multi_colors</c> 时，单色显示项跟随新颜色；
    /// 板型检查；逐耗材 / 逐头向量长度检查（单值按原版展开）；改颜色而未给 <c>flush_volumes_matrix</c> 时重算变色槽的冲刷量行列；最后整体校验（<see cref="SessionConfigValidation.FirstProblem"/>）。
    /// <paramref name="filamentCountHint"/> ≥ 0 时作为改前耗材数（否则取 <paramref name="current"/> 声明的耗材数）。
    /// </summary>
    public static ConfigPatchResult ApplyPatch(SessionConfig current, JsonElement patch, int filamentCountHint = -1) =>
        ApplyCore(current, patch, filamentCountHint, layer: false);

    /// <summary>
    /// 工程编辑层叠到组合结果上（照 RC2 <c>effective_project_config</c> / <c>apply_global_overrides</c>）：与 <see cref="ApplyPatch"/>
    /// 相同的键检查、规范化与单值展开（每头 / 每工艺列 / 每耗材），
    /// 但不做板型检查、不跟随单色、不重算冲刷量、不做整体校验（原版读有效配置时也不做；这些在编辑提交时各自做）。空层返回 <paramref name="current"/>。
    /// </summary>
    internal static ConfigPatchResult ApplyLayer(SessionConfig current, JsonElement layer)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (layer.ValueKind == JsonValueKind.Object && !layer.EnumerateObject().Any())
        {
            return new ConfigPatchResult(current, Success, null);
        }

        return ApplyCore(current, layer, -1, layer: true);
    }

    private static ConfigPatchResult ApplyCore(SessionConfig current, JsonElement patch, int filamentCountHint, bool layer)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (patch.ValueKind != JsonValueKind.Object)
        {
            return Fail(ConfigurationInvalid, "Configuration must be a JSON object");
        }

        var request = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty p in patch.EnumerateObject())
        {
            request[p.Name] = p.Value;
        }

        // 空对象照原版成功（键循环不执行，其后的合成转换、板型与整体校验照做）。
        int previousFilaments = filamentCountHint >= 0 ? filamentCountHint : DeclaredFilamentSlots(current._map);
        ImmutableSortedDictionary<string, string>.Builder b = current._map.ToBuilder();
        var givenCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var given = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, JsonElement> kv in request)
        {
            if (Config.U1tcoSwitches.IsRetired(kv.Key))
            {
                continue;   // 退役开关（负责人 12-18）：旧应用或插件仍可能发来，任何值都接受并丢弃，不决定行为
            }

            if (kv.Value.ValueKind != JsonValueKind.String)
            {
                return Fail(ConfigurationInvalid, "Option values must be native serialized strings");
            }

            string text = kv.Value.GetString()!;
            // 键名不变的旧值改写照原版：RC2 configure 逐键 set_deserialize_strict，内走 handle_legacy。
            if (ConfigTables.RewriteLegacy(kv.Key, text) is { } legacy && legacy.Key == kv.Key)
            {
                text = legacy.Text;
            }

            // 与当前值相同的 inherits / includes 照收（导入的工程配置可带非空 inherits，读回的配置须能原样送回）。
            if (kv.Key is "inherits" or "includes" && text.Length > 0
                && !(current._map.TryGetValue(kv.Key, out string? same) && string.Equals(same, text, StringComparison.Ordinal)))
            {
                return Fail(ConfigurationInvalid, "Resolve preset inheritance before submitting effective configuration");
            }

            if (string.Equals(kv.Key, CalibrationKey, StringComparison.Ordinal))
            {
                return Fail(ConfigurationInvalid, "use tco_set_machine_calibration");
            }

            if (!NativeOptionCodec.IsKnown(kv.Key))
            {
                return Fail(ConfigurationInvalid, "Unknown option: " + kv.Key);
            }

            if (!NativeOptionCodec.TryCanonicalize(kv.Key, text, out string canonical, out _))
            {
                return Fail(ConfigurationInvalid, kv.Key + ": invalid value");
            }

            // 长度检查按请求给出的元素个数（规范写法会把 scalar_when_uniform 的等值向量折成一个值）。
            if (NativeOptionCodec.TryGetItems(kv.Key, text, out string[] items))
            {
                givenCounts[kv.Key] = items.Length;
            }

            b[kv.Key] = canonical;
            given[kv.Key] = text;
        }

        if (!layer && ThumbnailsComposite(b) is { } thumbProblem)
        {
            return Fail(ConfigurationInvalid, thumbProblem);
        }

        if (!layer && SessionConfigValidation.BedTypeProblem(current._map, b) is { } plate)
        {
            return Fail(ConfigurationInvalid, plate);
        }

        bool colourEdit = !layer && request.ContainsKey("filament_colour");
        if (colourEdit && !request.ContainsKey("filament_multi_colors"))
        {
            FollowSingleColours(b);
        }

        if (VectorLengthProblem(b, request, givenCounts, previousFilaments, current._map) is { } problem)
        {
            return Fail(ConfigurationInvalid, problem);
        }

        if (colourEdit && !request.ContainsKey("flush_volumes_matrix") && RecomputeFlushForRecolouredSlots(current._map, b, SessionResources.FlushDataDir) is { } flushProblem)
        {
            return Fail(ConfigurationInvalid, flushProblem);
        }

        // 整体校验（原版 candidate.validate(true)）。请求给的键按原文校验：原版 set_deserialize 存 double 与完整向量，规范写法按 %g 取 6 位有效数字并折叠等值向量
        // （"100.0002%" 原版拒绝，规范写法为 100%）。未改的键取当前原值。
        ImmutableSortedDictionary<string, string>.Builder exact = current._exact.ToBuilder();
        foreach (KeyValuePair<string, string> kv in given)
        {
            if (NativeOptionCodec.KeepsExact(kv.Key, kv.Value, b[kv.Key]))
            {
                exact[kv.Key] = kv.Value;
            }
            else
            {
                exact.Remove(kv.Key);
            }
        }

        ResizeExact(b, exact);
        ImmutableSortedDictionary<string, string> map = b.ToImmutable();
        ImmutableSortedDictionary<string, string> kept = exact.ToImmutable();
        Dictionary<string, string> check = new(NativeOptionCodec.WithExact(map, kept), StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in given)
        {
            if (!kept.ContainsKey(kv.Key))
            {
                check[kv.Key] = kv.Value;
            }
        }

        if (!layer && SessionConfigValidation.FirstProblem(check) is { } invalid)
        {
            return Fail(ConfigurationInvalid, invalid);
        }

        return new ConfigPatchResult(new SessionConfig(map, kept), Success, null);
    }

    /// <summary>configure 套用请求后的合成转换中的 thumbnails 一项（照 Lix <c>make_and_check_thumbnail_list</c>）：按 ',' 拆成 "宽x高/扩展名"，扩展名缺省取
    /// <c>thumbnails_format</c>，读成功的项改写成 "宽x高/扩展名, …"；有错时整条失败，消息同原版异常文本。返回错误文本，无错为 null。原版同一函数里的 wiping_volumes_matrix
    /// 一项只对旧配置生效，不做。</summary>
    private static string? ThumbnailsComposite(ImmutableSortedDictionary<string, string>.Builder b)
    {
        if (!b.TryGetValue("thumbnails", out string? serialized) || serialized.Length == 0)
        {
            return null;
        }

        // 会话存原版序列化文本，按原版 unescape_string_cstyle 读回内存值再解析。改写结果只含数字、x、/、扩展名与 ", "，无须转义。
        string text = Config.ConfigTextCodec.TryUnescapeCStyle(serialized, out string decoded) ? decoded : serialized;
        if (text.Length == 0)
        {
            return null;
        }

        string defExt = b.TryGetValue("thumbnails_format", out string? f) ? f : string.Empty;
        string[] names = ["PNG", "JPG", "QOI", "BTT_TFT", "COLPIC"];
        bool invalidVal = false, outOfRange = false, invalidExt = false;
        var items = new List<string>();
        List<string> tokens = [.. text.Split(',')];
        if (tokens[^1].Length == 0)
        {
            tokens.RemoveAt(tokens.Count - 1); // std::getline 不产生末尾的空段
        }

        foreach (string token in tokens)
        {
            int x = token.IndexOf('x', StringComparison.Ordinal);
            string first = x < 0 ? token : token[..x];
            if (first.Length == 0)
            {
                invalidVal = true;
                continue;
            }

            string rest = x < 0 ? string.Empty : token[(x + 1)..];
            int slash = rest.IndexOf('/', StringComparison.Ordinal);
            string second = slash < 0 ? rest : rest[..slash];
            if (x < 0 || second.Length == 0)
            {
                invalidVal = true;
                continue;
            }

            double w = StreamDouble(first), h = StreamDouble(second);
            if (!(0 < w && w < 1000 && 0 < h && h < 1000))
            {
                outOfRange = true;
                continue;
            }

            string ext = slash < 0 ? string.Empty : rest[(slash + 1)..];
            int more = ext.IndexOf('/', StringComparison.Ordinal);
            ext = more < 0 ? ext : ext[..more];
            if (ext.Length == 0)
            {
                ext = defExt.Length == 0 ? "PNG" : defExt;
            }

            ext = ext.ToUpperInvariant();
            if (Array.IndexOf(names, ext) < 0)
            {
                ext = "PNG";
                invalidExt = true;
            }

            items.Add(NativeOptionCodec.FormatG(w) + "x" + NativeOptionCodec.FormatG(h) + "/" + ext);
        }

        if (invalidVal || outOfRange || invalidExt)
        {
            string error = "\nInvalid value provided for parameter thumbnails: " + text;
            error += invalidVal ? "\n - Invalid input format. Expected vector of dimensions in the following format: \"XxY/EXT, XxY/EXT, ...\"" : string.Empty;
            error += outOfRange ? "\n - Input value is out of range" : string.Empty;
            error += invalidExt ? "\n - Some extension in the input is invalid" : string.Empty;
            return error;
        }

        if (items.Count > 0)
        {
            b["thumbnails"] = string.Join(", ", items);
        }

        return null;
    }

    /// <summary><c>std::istringstream(s) &gt;&gt; double</c>（参照构建为 libc++ 的
    /// num_get）：跳过前导空白，贪婪收下可能属于数的字符（数字、十六进制字母、x、p、i、n、正负号、小数点），整段读不成十进制数时失败、值为 0（如 "48ex48" 的 "48e"）。</summary>
    private static double StreamDouble(string s)
    {
        int i = 0;
        while (i < s.Length && char.IsWhiteSpace(s[i]))
        {
            i++;
        }

        int start = i;
        while (i < s.Length && "0123456789abcdefABCDEFxXpPiInN+-.".Contains(s[i], StringComparison.Ordinal))
        {
            i++;
        }

        string run = s[start..i];
        return System.Text.RegularExpressions.Regex.IsMatch(run, @"^[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?$")
            && double.TryParse(run, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : 0;
    }

    /// <summary>原版 load_from_json 当元字段收进 key_values、不进配置也不报的 JSON 键（不分大小写；照 Lix Config.cpp，inherits / include 在
    /// load_inherits_to_config 为真时照普通键读）。</summary>
    internal static readonly HashSet<string> JsonMetaKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "version", "is_custom_defined", "name", "url", "type", "setting_id", "filament_id", "from", "description", "instantiation", "renamed_from",
    };

    /// <summary>文件的工程配置叠到 <see cref="Defaults"/>
    /// 上。原版不认的键丢弃（"Discarded"，去重按字节序排后追加在其他变更之后）；值读不成（含枚举名不认）换成该键缺省（"Replaced"，旧值为文件原文）；校准键静默去掉，<paramref name="calibrationStripped"/>
    /// 报告是否去过。</summary>
    /// <param name="projectJson">文件为 3MF 工程配置（<c>project_settings.config</c>）时为真，照原版 <c>ConfigBase::load_from_json</c> 读：JSON
    /// 元字段（version、name、from 等）不进配置也不报；handle_legacy 整个丢掉的键不进配置，记为 Discarded；<c>different_settings_to_system</c> 的值照 handle_legacy
    /// 改写。</param>
    /// <param name="keepVolumeMap">读工程的组合结果（工程级键取文件值）：<c>filament_volume_map</c> 的项数照原样，不按槽数对齐。</param>
    public static SessionConfig FromFileConfig(IEnumerable<KeyValuePair<string, string>> raw, List<CompatibilityChange> changes, out bool calibrationStripped, bool projectJson = false,
        bool keepVolumeMap = false)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(changes);
        calibrationStripped = false;
        ImmutableSortedDictionary<string, string>.Builder b = Defaults._map.ToBuilder();
        ImmutableSortedDictionary<string, string>.Builder exact = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        var discarded = new SortedSet<string>(StringComparer.Ordinal);
        var unknown = new HashSet<string>(StringComparer.Ordinal); // 本软件不认识的键（不含原版同样丢弃的旧键）
        // 退役的宿主键 u1tco_bambu_overhang_totally_speed：文件里没有 overhang_totally_speed 时值搬过去，旧键照不认的键记 Discarded。
        List<KeyValuePair<string, string>> pairs = [.. raw];
        var given = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in pairs)
        {
            given[kv.Key] = kv.Value ?? string.Empty;
        }

        if (GCode.BambuOverhangKeys.CarriedLegacy(given.ContainsKey, k => given[k]) is { } carried)
        {
            pairs.Add(new(GCode.BambuOverhangKeys.TotallySpeed, carried));
        }

        foreach (KeyValuePair<string, string> kv in pairs)
        {
            if (string.Equals(kv.Key, CalibrationKey, StringComparison.Ordinal))
            {
                calibrationStripped = true;
                continue;
            }

            // 退役开关（负责人 12-18）：旧工程、旧配置里的值接受并丢弃，不进会话、不报告、不写回。
            if (Config.U1tcoSwitches.IsRetired(kv.Key))
            {
                continue;
            }

            string value = kv.Value ?? string.Empty;
            string key = kv.Key;
            if (projectJson)
            {
                if (JsonMetaKeys.Contains(kv.Key))
                {
                    continue;
                }

                if (Mdl.ThreeMf.Write.ProjectSettingsWriteback.LegacyDropped(kv.Key))
                {
                    discarded.Add(kv.Key);
                    continue;
                }

                if (string.Equals(kv.Key, "different_settings_to_system", StringComparison.Ordinal))
                {
                    value = Mdl.ThreeMf.Write.ProjectSettingsWriteback.RewriteDifferentSettingsValue(value);
                }

                // handle_legacy 的改名与按值改写（如六个图案键的 zig-zag → rectilinear；照 Lix PrintConfig.cpp）。
                if (ConfigTables.RewriteLegacy(key, value) is { } legacy)
                {
                    if (legacy.Key.Length == 0)
                    {
                        discarded.Add(kv.Key);
                        continue;
                    }

                    (key, value) = (legacy.Key, legacy.Text);
                }
            }

            if (!NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec))
            {
                discarded.Add(key);
                unknown.Add(key);
                continue;
            }

            if (NativeOptionCodec.TryCanonicalize(key, value, out string canonical, out _))
            {
                b[key] = canonical;
                if (NativeOptionCodec.KeepsExact(key, value, canonical))
                {
                    exact[key] = value;
                }
                else
                {
                    exact.Remove(key);
                }

                continue;
            }

            exact.Remove(key);

            if (NativeOptionCodec.TryCanonicalize(key, spec.Default, out string fallback, out _))
            {
                b[key] = fallback;
                changes.Add(new CompatibilityChange(key, kv.Value, fallback, "Replaced", Unsupported: true));
            }
            else
            {
                b.Remove(key);
                changes.Add(new CompatibilityChange(key, kv.Value, null, "Replaced", Unsupported: true));
            }
        }

        foreach (string key in discarded)
        {
            changes.Add(new CompatibilityChange(key, null, null, "Discarded", Unsupported: unknown.Contains(key)));
        }

        // 原版读工程配置不改 filament_volume_map 的长度（4 色工程、该键 1 项，导入后 configuration 仍为 "0"）；读工程的组合结果（<paramref name="keepVolumeMap"/>，工程级键取文件值）同样不改。
        string? volumeMap = (projectJson || keepVolumeMap) && b.TryGetValue("filament_volume_map", out string? vm) ? vm : null;
        NormalizeFilamentArrays(b);
        if (volumeMap is not null)
        {
            b["filament_volume_map"] = volumeMap;
        }

        ResizeExact(b, exact);
        return new SessionConfig(b.ToImmutable(), exact.ToImmutable());
    }

    /// <summary>设一个键（<paramref name="canonical"/> 须已是规范写法）。</summary>
    public SessionConfig With(string key, string canonical)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(canonical);
        return new SessionConfig(_map.SetItem(key, canonical), _exact.Remove(key)); // 调用方给的就是规范值，旧原文作废
    }

    /// <summary>去掉一个键（没有时原样返回）。</summary>
    internal SessionConfig Without(string key) =>
        _map.ContainsKey(key) || _exact.ContainsKey(key) ? new SessionConfig(_map.Remove(key), _exact.Remove(key)) : this;

    /// <summary>叠上多个键（值须已是规范写法）。</summary>
    public SessionConfig Overlay(IEnumerable<KeyValuePair<string, string>> canonicalPairs)
    {
        ArgumentNullException.ThrowIfNull(canonicalPairs);
        ImmutableSortedDictionary<string, string>.Builder b = _map.ToBuilder();
        ImmutableSortedDictionary<string, string>.Builder exact = _exact.ToBuilder();
        foreach (KeyValuePair<string, string> kv in canonicalPairs)
        {
            b[kv.Key] = kv.Value;
            exact.Remove(kv.Key); // 同上
        }

        return new SessionConfig(b.ToImmutable(), exact.ToImmutable());
    }

    /// <summary>点表键（如 printable_area）的各点。</summary>
    public bool TryGetPoints(string key, out (double X, double Y)[] pts)
    {
        pts = [];
        if (!NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec) || spec.Kind != NativeKind.Points
            || !TryGetExact(key, out string text) || !NativeOptionCodec.TryParseItems(spec, text, out string[] items, exact: true))
        {
            return false;
        }

        var result = new (double X, double Y)[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            int x = items[i].IndexOf('x', StringComparison.Ordinal);
            if (!NativeOptionCodec.TryNumber(items[i][..x], false, out result[i].X, out _)
                || !NativeOptionCodec.TryNumber(items[i][(x + 1)..], false, out result[i].Y, out _))
            {
                return false;
            }
        }

        pts = result;
        return true;
    }

    /// <summary>数值标量键（浮点、整数、百分比、浮点或百分比；百分比取数值本身）。</summary>
    public bool TryGetDouble(string key, out double v)
    {
        v = 0;
        return NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec)
            && spec.Kind is NativeKind.Float or NativeKind.Int or NativeKind.Percent or NativeKind.FloatOrPercent
            && TryGetExact(key, out string text)
            && NativeOptionCodec.TryNumber(NativeOptionCodec.TrimC(text), true, out v, out _);
    }

    /// <summary>数值向量键的首元素（nil 或空向量为 false）；标量数值键同 <see cref="TryGetDouble"/>。</summary>
    public bool TryGetFirstDouble(string key, out double v)
    {
        v = 0;
        if (!NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec))
        {
            return false;
        }

        if (!spec.IsVector)
        {
            return TryGetDouble(key, out v);
        }

        return spec.Kind is NativeKind.Floats or NativeKind.Ints or NativeKind.Percents or NativeKind.FloatsOrPercents or NativeKind.Bools
            && TryGetExact(key, out string text) && NativeOptionCodec.TryGetExactItems(key, text, out string[] items) && items.Length > 0
            && NativeOptionCodec.TryNumber(items[0], true, out v, out _);
    }

    // ---- configure 内部 ----

    private static ConfigPatchResult Fail(string code, string message) => new(null, code, message);

    private static bool TryGetItems(IReadOnlyDictionary<string, string> map, string key, out string[] items)
    {
        items = [];
        return map.TryGetValue(key, out string? text) && NativeOptionCodec.TryGetItems(key, text, out items);
    }

    /// <summary>头数（nozzle_diameter 元素数，至少 1）与工艺列数（print_extruder_id 多于 1 项时为其项数，否则同头数）。</summary>
    private static (int Heads, int Columns) HeadsAndColumns(IReadOnlyDictionary<string, string> map)
    {
        int heads = TryGetItems(map, "nozzle_diameter", out string[] noz) && noz.Length > 0 ? noz.Length : 1;
        int columns = TryGetItems(map, "print_extruder_id", out string[] cols) && cols.Length > 1 ? cols.Length : heads;
        return (heads, columns);
    }

    private static int DeclaredFilamentSlots(IReadOnlyDictionary<string, string> map)
    {
        foreach (string key in (string[])["filament_settings_id", "filament_colour"])
        {
            if (TryGetItems(map, key, out string[] items) && items.Length > 0)
            {
                return items.Length;
            }
        }

        return 1;
    }

    /// <summary>改色时，长度与颜色表相同的 filament_multi_colors 中单色项（不含空格）换成新颜色；多色项不动。</summary>
    private static void FollowSingleColours(ImmutableSortedDictionary<string, string>.Builder b)
    {
        if (!TryGetItems(b, "filament_multi_colors", out string[] multi) || !TryGetItems(b, "filament_colour", out string[] colours)
            || multi.Length != colours.Length)
        {
            return;
        }

        var next = (string[])multi.Clone();
        for (int i = 0; i < next.Length; i++)
        {
            if (!next[i].Contains(' ', StringComparison.Ordinal))
            {
                next[i] = colours[i];
            }
        }

        b["filament_multi_colors"] = NativeOptionCodec.BuildVector("filament_multi_colors", next);
    }

    /// <summary>逐头 / 逐耗材向量的长度（照 RC2 vector_length_problem 的规则）：scalar_when_uniform 键收 1、头数或工艺列数；耗材预设选项收 1、耗材数或变体数；槽数组收耗材数（显示数组另收
    /// 1，缺省为空表的另收 0）。检查请求里的键；耗材数变了时另查配置里全部这类键，头数或工艺列数变了时另查全部 scalar_when_uniform 键（否则读回的配置再送 configure 会被拒）。不合时返回 "&lt;key&gt;: N
    /// values given; expected ..."。</summary>
    private static string? VectorLengthProblem(ImmutableSortedDictionary<string, string>.Builder b, SortedDictionary<string, JsonElement> request,
        Dictionary<string, int> givenCounts, int previousFilaments, IReadOnlyDictionary<string, string> previous)
    {
        (int heads, int columns) = HeadsAndColumns(b);
        (int previousHeads, int previousColumns) = HeadsAndColumns(previous);
        int filaments = DeclaredFilamentSlots(b);
        int variants = TryGetItems(b, "filament_self_index", out string[] vars) && vars.Length > filaments ? vars.Length : filaments;

        var keys = new List<string>(request.Keys);
        if (filaments != previousFilaments)
        {
            foreach (string key in b.Keys)
            {
                if (!request.ContainsKey(key) && NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec s) && (IsFilamentOption(s) || IsSlotArray(key)))
                {
                    keys.Add(key);
                }
            }
        }

        if (heads != previousHeads || columns != previousColumns)
        {
            foreach (string key in b.Keys)
            {
                if (!request.ContainsKey(key) && NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec s) && s.ScalarWhenUniform && !keys.Contains(key))
                {
                    keys.Add(key);
                }
            }
        }

        foreach (string key in keys)
        {
            if (!NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec) || !spec.IsVector || !TryGetItems(b, key, out string[] items))
            {
                continue;
            }

            int given = givenCounts.TryGetValue(key, out int g) ? g : items.Length;
            string expected;
            if (spec.ScalarWhenUniform)
            {
                if (given == 1)
                {
                    b[key] = NativeOptionCodec.Serialize(spec, NativeOptionCodec.Resize(spec, items, columns));
                    continue;
                }

                if (given == heads || given == columns)
                {
                    continue;
                }

                expected = "1 or " + Num(heads) + " (one per tool head)";
                if (columns != heads)
                {
                    expected += " or " + Num(columns) + " (one per process column)";
                }
            }
            else if (IsFilamentOption(spec))
            {
                bool perVariant = string.Equals(spec.Load.Variant, "filament", StringComparison.Ordinal) && variants != filaments;
                if (given == 1)
                {
                    b[key] = NativeOptionCodec.Serialize(spec, NativeOptionCodec.Resize(spec, items, filaments));
                    continue;
                }

                if (given == filaments || (perVariant && given == variants))
                {
                    continue;
                }

                expected = "1 (all filaments) or " + Num(filaments) + " (one per filament)";
                if (perVariant)
                {
                    expected += " or " + Num(variants) + " (one per filament variant)";
                }
            }
            else if (IsSlotArray(key))
            {
                bool display = Array.IndexOf(DisplaySlotKeys, key) >= 0;
                bool emptyDefault = NativeOptionCodec.TryParseItems(spec, spec.Default, out string[] d) && d.Length == 0;
                if (given == filaments || (display && given == 1) || (given == 0 && emptyDefault))
                {
                    continue;
                }

                expected = (display ? "1 or " : string.Empty) + Num(filaments) + " (one per filament slot)";
            }
            else
            {
                continue;
            }

            return key + ": " + Num(given) + " values given; expected " + expected;
        }

        return null;
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);

    /// <summary>规范值改长 / 截短后（按耗材数、头数补齐）原文同样按规范值的元素数改长，仍代表规范值时保留，否则作废：原版 resize 的是 double 向量，补出的元素就是原值（否则改长后内部计算读到舍入值）。</summary>
    private static void ResizeExact(ImmutableSortedDictionary<string, string>.Builder b, ImmutableSortedDictionary<string, string>.Builder exact)
    {
        foreach (KeyValuePair<string, string> kv in new List<KeyValuePair<string, string>>(exact))
        {
            if (!b.TryGetValue(kv.Key, out string? canonical))
            {
                exact.Remove(kv.Key);
                continue;
            }

            if (NativeOptionCodec.ExactMatches(kv.Key, kv.Value, canonical))
            {
                continue;
            }

            if (NativeOptionCodec.TryGetSpec(kv.Key, out NativeOptionSpec spec) && spec.IsVector
                && NativeOptionCodec.TryParseItems(spec, canonical, out string[] target)
                && NativeOptionCodec.TryParseItems(spec, kv.Value, out string[] raw, exact: true) && raw.Length > 0)
            {
                string resized = NativeOptionCodec.Serialize(spec, NativeOptionCodec.Resize(spec, raw, target.Length));
                if (NativeOptionCodec.ExactMatches(kv.Key, resized, canonical))
                {
                    exact[kv.Key] = resized;
                    continue;
                }
            }

            exact.Remove(kv.Key);
        }
    }

    /// <summary>读入文件配置后把逐耗材数组补到耗材槽数（原版加载工程时同样按槽数补齐）：耗材选项长度不合时按槽数改长（逐变体数组合于变体数的保留）；槽数组长度不合时改长（显示数组的 1 个值、缺省为空表的 0 个值保留）。保证读回能原样交回 configure。</summary>
    private static void NormalizeFilamentArrays(ImmutableSortedDictionary<string, string>.Builder b)
    {
        int filaments = DeclaredFilamentSlots(b);
        int variants = TryGetItems(b, "filament_self_index", out string[] vars) && vars.Length > filaments ? vars.Length : filaments;
        foreach (string key in new List<string>(b.Keys))
        {
            if (!NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec) || !spec.IsVector || !TryGetItems(b, key, out string[] items)
                || items.Length == filaments)
            {
                continue;
            }

            if (IsSlotArray(key))
            {
                bool display = Array.IndexOf(DisplaySlotKeys, key) >= 0;
                bool emptyDefault = NativeOptionCodec.TryParseItems(spec, spec.Default, out string[] d) && d.Length == 0;
                if ((display && items.Length == 1) || (items.Length == 0 && emptyDefault))
                {
                    continue;
                }
            }
            else if (IsFilamentOption(spec))
            {
                // 逐变体的耗材数组长度合于变体数时保留；其余长度不合的按耗材数改长（否则读回交不回 configure）。
                bool perVariant = string.Equals(spec.Load.Variant, "filament", StringComparison.Ordinal) && variants != filaments;
                if (perVariant && items.Length == variants)
                {
                    continue;
                }
            }
            else
            {
                continue;
            }

            b[key] = NativeOptionCodec.Serialize(spec, NativeOptionCodec.Resize(spec, items, filaments));
        }
    }

    internal static bool IsFilamentOption(NativeOptionSpec spec)
    {
        if (spec.Key is "compatible_printers" or "compatible_prints")
        {
            return false;
        }

        foreach (string t in spec.PresetTypes)
        {
            if (string.Equals(t, "filament", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSlotArray(string key) => Array.IndexOf(SlotKeys, key) >= 0 || Array.IndexOf(DisplaySlotKeys, key) >= 0;

    /// <summary>
    /// 改前改后颜色表等长时，各头冲刷矩阵中变色槽的行与列换成缺省冲刷量（原版 auto_calculate_flush 缺省 "all"）。缺省冲刷量取 <see cref="FlushVolumes.Defaults"/>
    /// （与 flush-defaults 同一份计算：只留一个读表器）；混色槽与对角线不动。失败时返回消息（配置读不出、或 Worker 没有 <c>--resources</c>）。
    /// </summary>
    internal static string? RecomputeFlushForRecolouredSlots(IReadOnlyDictionary<string, string> before, ImmutableSortedDictionary<string, string>.Builder b, string? flushDataDir)
    {
        if (!TryGetItems(before, "filament_colour", out string[] oldColours) || !TryGetItems(b, "filament_colour", out string[] newColours)
            || oldColours.Length != newColours.Length || !TryGetItems(b, "flush_volumes_matrix", out string[] cells))
        {
            return null;
        }

        var recoloured = new List<int>();
        for (int slot = 0; slot < newColours.Length; slot++)
        {
            if (!string.Equals(oldColours[slot], newColours[slot], StringComparison.Ordinal))
            {
                recoloured.Add(slot);
            }
        }

        if (recoloured.Count == 0)
        {
            return null;
        }

        if (flushDataDir is not { } dir)
        {
            return "Flush data resources are not available: the worker was started without --resources.";
        }

        FlushDefaultsResult defaults;
        try
        {
            defaults = FlushVolumes.Defaults(b, dir);
        }
        catch (FlushDefaultsException e)
        {
            return e.Message;
        }

        int n = defaults.Filaments;
        if (cells.Length != defaults.Heads * n * n)
        {
            return null; // 矩阵形状与头数、耗材数不合时不动（长度规则另查）
        }

        var physical = new HashSet<int>(defaults.PhysicalSlots);
        for (int head = 0; head < defaults.Heads; head++)
        {
            double[] m = defaults.DefaultMatrices[head];
            int offset = head * n * n;
            foreach (int slot in recoloured)
            {
                if (!physical.Contains(slot))
                {
                    continue;
                }

                for (int other = 0; other < n; other++)
                {
                    if (other == slot || !physical.Contains(other))
                    {
                        continue;
                    }

                    cells[offset + (slot * n) + other] = NativeOptionCodec.FormatG(m[(slot * n) + other]);
                    cells[offset + (other * n) + slot] = NativeOptionCodec.FormatG(m[(other * n) + slot]);
                }
            }
        }

        b["flush_volumes_matrix"] = NativeOptionCodec.BuildVector("flush_volumes_matrix", cells);
        return null;
    }

    // ---- 缺省与 JSON ----

    private static SessionConfig BuildDefaults()
    {
        ImmutableSortedDictionary<string, string>.Builder b = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (string key in NativeOptionCodec.AllKeys)
        {
            if (string.Equals(key, CalibrationKey, StringComparison.Ordinal) || !NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec) || !spec.InFullPrintConfig)
            {
                continue;
            }

            if (NativeOptionCodec.TryCanonicalize(key, spec.Default, out string canonical, out _))
            {
                b[key] = canonical;
            }
        }

        return new SessionConfig(b.ToImmutable());
    }

    private static void AppendJsonString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                    {
                        sb.Append("\\u00").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        sb.Append('"');
    }
}
