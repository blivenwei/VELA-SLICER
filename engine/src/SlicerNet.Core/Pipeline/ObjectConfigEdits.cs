using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using SlicerNet.Core.Config;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Session;

namespace SlicerNet.Core.Pipeline;

/// <summary>切片请求的一条逐对象设置：物体序号、零件序号（−1 为物体本身）与补丁。补丁按键字节序，值为原版序列化文本，null 删除该覆盖（<c>extruder</c> 不收 null）。</summary>
public sealed record ObjectConfigEdit(int ObjectIndex, int VolumeIndex, IReadOnlyList<KeyValuePair<string, string?>> Config)
{
    public bool HasProcessKeys
    {
        get
        {
            foreach (KeyValuePair<string, string?> kv in Config)
            {
                if (kv.Key != "extruder")
                {
                    return true;
                }
            }

            return false;
        }
    }
}

/// <summary>
/// <c>slice --object-configs</c>：读文件与按数组顺序应用到选盘后的场景。
/// 原版怎么做〔RC2 应用 <c>WorkerHost.cs</c>；原生桥 <c>orca_bridge.cpp</c>、<c>object_settings.inc</c>〕：
/// 每条在目标现有设置上合并；键为 <c>extruder</c> 或可写的工艺键（物体收区域类与对象类，零件只收区域类）；值为字符串或 null，null 删除覆盖；
/// 物体耗材 1..N、零件 0..N（0 删去零件自身值、跟随物体）；物体级耗材删去该物体全部模型零件自身的耗材；含工艺键时叠放后的生效配置须过
/// <c>validate(true)</c>；下标越界整单失败，不跳过。下标按原版按盘导入后的场景（Lix <c>bbs_3mf.cpp</c> 只装所选盘的物体），
/// 与本库选盘（<see cref="M4Inputs.SelectPlate(Scene, int)"/>）后的序号相同。
/// </summary>
public static class ObjectConfigEdits
{
    private const string ExtruderKey = "extruder";

    private const int MaxKeys = 5000;
    private const int MaxBytes = 1024 * 1024;
    private const int MaxValueBytes = 65536;

    private static readonly JsonWriterOptions CompactOptions = new() { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>读 JSON 数组 <c>[{objectIndex, volumeIndex, config: {&lt;键&gt;: "&lt;值&gt;" | null}}]</c>。形状不合、键不可写、超出原版预算返回
    /// null，<paramref name="error"/> 说明第一处问题（用法错误，退出码 2）。值的读法与范围在应用时判。</summary>
    public static IReadOnlyList<ObjectConfigEdit>? Parse(byte[] json, out string? error)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                error = "--object-configs must be a JSON array";
                return null;
            }

            var edits = new List<ObjectConfigEdit>();
            int entry = 0;
            foreach (JsonElement e in doc.RootElement.EnumerateArray())
            {
                if (ParseEntry(e, out string? problem) is not { } edit)
                {
                    error = "--object-configs entry " + entry.ToString(CultureInfo.InvariantCulture) + ": " + problem;
                    return null;
                }

                edits.Add(edit);
                entry++;
            }

            error = null;
            return edits;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            error = "--object-configs is not valid JSON";
            return null;
        }
    }

    /// <summary>规范 JSON（交引擎的暂存文件）：字段与补丁键按固定次序，值原样。</summary>
    public static byte[] Write(IReadOnlyList<ObjectConfigEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartArray();
            foreach (ObjectConfigEdit edit in edits)
            {
                w.WriteStartObject();
                w.WriteNumber("objectIndex", edit.ObjectIndex);
                w.WriteNumber("volumeIndex", edit.VolumeIndex);
                w.WritePropertyName("config");
                WriteConfig(w, edit.Config);
                w.WriteEndObject();
            }

            w.WriteEndArray();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// 整体校验的底，照原版回放时的上下文配置〔RC2 <c>orca_bridge.cpp</c> 导入：缺省 ← 3MF 工程配置 ← 所选盘的盘级配置（全部盘导入且多于一盘时不叠）；
    /// <c>orca_set_config_json</c>：configurationJson 叠在最上；其后才回放 objectConfigs，TCO 覆盖更晚〕：
    /// <paramref name="documents"/> 自下而上逐份叠放（null 跳过），同键上层为准；都没写的键由整体校验按原版缺省取。调用方传未补缺省的文档
    /// （补缺省会盖掉下层的值），不含 <c>--set</c>、自动恒等映射、螺旋花瓶归一、映射补齐等后加的层。键 → 原文；原版读不成的值不进。
    /// 用原文而不用规范写法：规范写法按 %g 取 6 位有效数字并折叠等值向量，校验须看原值（原版 <c>set_deserialize</c> 存 double）。
    /// </summary>
    internal static Dictionary<string, string> BaseMap(params ConfigDocument?[] documents)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (ConfigDocument? doc in documents)
        {
            if (doc is null)
            {
                continue;
            }

            foreach (KeyValuePair<string, ConfigValue> kv in doc.Entries)
            {
                string text = ConfigValueFactory.ToLineText(kv.Key, kv.Value);
                if (NativeOptionCodec.TryCanonicalize(kv.Key, text, out _, out _))
                {
                    map[kv.Key] = text;
                }
            }
        }

        return map;
    }

    private const string EntryShape = "must be {objectIndex: int >= 0, volumeIndex: int >= -1, config: {<option>: \"<value>\" | null}}";

    private static ObjectConfigEdit? ParseEntry(JsonElement e, out string? problem)
    {
        problem = EntryShape;
        if (e.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        int? obj = null;
        int? volume = null;
        JsonElement? config = null;
        int fields = 0;
        foreach (JsonProperty p in e.EnumerateObject())
        {
            fields++;
            switch (p.Name)
            {
                case "objectIndex" when p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out int o) && o >= 0:
                    obj = o;
                    break;
                case "volumeIndex" when p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out int v) && v >= -1:
                    volume = v;
                    break;
                case "config" when p.Value.ValueKind == JsonValueKind.Object:
                    config = p.Value;
                    break;
                default:
                    return null;
            }
        }

        if (fields != 3 || obj is not { } oi || volume is not { } vi || config is not { } c)
        {
            return null;
        }

        return ConfigOf(c, vi >= 0, out problem) is { } patch ? new ObjectConfigEdit(oi, vi, patch) : null;
    }

    /// <summary>补丁：非空，≤ 5000 键、紧凑 JSON ≤ 1 MiB；键为 <c>extruder</c>（十进制整数全串，不收 null）或该层可写的工艺键；值为字符串（≤ 65536 字节、不含 NUL）或
    /// null。同键出现两次按用法错误（原版 JSON 对象不会有重键，这里不猜取哪一个）。</summary>
    private static List<KeyValuePair<string, string?>>? ConfigOf(JsonElement config, bool part, out string? problem)
    {
        var patch = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (JsonProperty p in config.EnumerateObject())
        {
            string key = p.Name;
            if (patch.ContainsKey(key))
            {
                problem = "config repeats option " + key;
                return null;
            }

            if (key != ExtruderKey && !Session.ObjectConfigEdit.IsProcessKey(key, part))
            {
                problem = "unsupported " + (part ? "part" : "object") + " option " + key;
                return null;
            }

            bool extruder = key == ExtruderKey;
            if (p.Value.ValueKind == JsonValueKind.Null && !extruder)
            {
                patch[key] = null;
                continue;
            }

            string? text = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null;
            if (text is null || Encoding.UTF8.GetByteCount(text) > MaxValueBytes || text.Contains('\0', StringComparison.Ordinal) || (extruder && !IsDecimal(text)))
            {
                problem = extruder ? "extruder must be a decimal integer string" : key + " must be a string of at most 65536 bytes without NUL, or null";
                return null;
            }

            patch[key] = text;
        }

        var list = new List<KeyValuePair<string, string?>>(patch);
        if (list.Count == 0 || list.Count > MaxKeys || CompactLength(list) > MaxBytes)
        {
            problem = "config must have 1.." + MaxKeys.ToString(CultureInfo.InvariantCulture) + " options and at most 1 MiB";
            return null;
        }

        problem = null;
        return list;
    }

    private static bool IsDecimal(string text)
    {
        int start = text.StartsWith('-') ? 1 : 0;
        if (text.Length <= start)
        {
            return false;
        }

        for (int i = start; i < text.Length; i++)
        {
            if (text[i] is < '0' or > '9')
            {
                return false;
            }
        }

        return int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);
    }

    private static void WriteConfig(Utf8JsonWriter w, IReadOnlyList<KeyValuePair<string, string?>> config)
    {
        w.WriteStartObject();
        foreach (KeyValuePair<string, string?> kv in config)
        {
            if (kv.Value is null)
            {
                w.WriteNull(kv.Key);
            }
            else
            {
                w.WriteString(kv.Key, kv.Value);
            }
        }

        w.WriteEndObject();
    }

    private static int CompactLength(IReadOnlyList<KeyValuePair<string, string?>> config)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, CompactOptions))
        {
            WriteConfig(w, config);
        }

        return buffer.WrittenCount;
    }

    /// <summary>
    /// 按数组顺序应用到选盘后的场景。<paramref name="slots"/> 为本单的耗材号上限：物理槽数 P 加启用的混色行数（MixGuard.FilamentIdLimit，虚拟号接在物理号之后）；<paramref
    /// name="baseMap"/> 给出整体校验的底
    /// （生效配置，<see cref="BaseMap"/>），只在有含工艺键的条目时求一次。有一条不合（下标越界、耗材号不在范围内、值读不成、整体校验不过）时返回 null，
    /// <paramref name="error"/> 为该条的说明（用法错误，退出码 2）。
    /// </summary>
    internal static Scene? Apply(Scene scene, IReadOnlyList<ObjectConfigEdit> edits, int slots, Func<Dictionary<string, string>> baseMap, out Messages.MessageText? error)
    {
        var objects = new List<ModelObject>(scene.Objects);
        Dictionary<string, string>? baseline = null;
        for (int k = 0; k < edits.Count; k++)
        {
            ObjectConfigEdit edit = edits[k];
            if (ApplyOne(objects, edit, slots, () => baseline ??= baseMap()) is { } problem)
            {
                error = Messages.MessageTable.Text("E-CLI-USAGE.object_configs", ("entry", Text(k)), ("detail", problem));
                return null;
            }
        }

        error = null;
        return new Scene(scene.Style, objects, scene.Plates, scene.Report, scene.Features, scene.PlateSettings, sourceFormat: scene.SourceFormat)
        {
            GeneratorApplication = scene.GeneratorApplication,
            GeneratorOrcaSlicer = scene.GeneratorOrcaSlicer,
            CustomGcodes = scene.CustomGcodes,
        };
    }

    private static string? ApplyOne(List<ModelObject> objects, ObjectConfigEdit edit, int slots, Func<Dictionary<string, string>> baseMap)
    {
        if (edit.ObjectIndex >= objects.Count)
        {
            return "object index " + Text(edit.ObjectIndex) + " is outside the model (" + Text(objects.Count) + " object(s))";
        }

        ModelObject obj = objects[edit.ObjectIndex];
        if (edit.VolumeIndex >= obj.Parts.Count)
        {
            return "volume index " + Text(edit.VolumeIndex) + " is outside object " + Text(edit.ObjectIndex) + " (" + Text(obj.Parts.Count) + " part(s))";
        }

        bool part = edit.VolumeIndex >= 0;
        List<KeyValuePair<string, string>> settings = [.. part ? obj.Parts[edit.VolumeIndex].Settings : obj.Settings];
        bool extruderGiven = false;
        foreach (KeyValuePair<string, string?> kv in edit.Config)
        {
            string? value = kv.Value;
            if (kv.Key == ExtruderKey)
            {
                int n = int.Parse(value!, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                if (n < (part ? 0 : 1) || n > slots)
                {
                    return "extruder " + Text(n) + " is outside the available filament slots (" + (part ? "0" : "1") + ".." + Text(slots) + ")";
                }

                value = n == 0 ? null : Text(n);
                extruderGiven = true;
            }
            else if (value is not null && !NativeOptionCodec.TryCanonicalize(kv.Key, value, out _, out _))
            {
                // 按原版类型读得成才收；存原文（与 3MF 自带覆盖同一写法），不存规范写法：后者会舍入数值、折叠等值向量。
                return kv.Key + ": invalid value";
            }

            Replace(settings, kv.Key, value);
        }

        List<Part> parts = [.. obj.Parts];
        if (part)
        {
            parts[edit.VolumeIndex] = parts[edit.VolumeIndex].WithSettings(settings);
        }
        else if (extruderGiven)
        {
            // 物体级耗材删去该物体全部模型零件自身的耗材，修饰体等不动〔原版 orca_bridge.cpp〕。
            for (int p = 0; p < parts.Count; p++)
            {
                if (parts[p].Kind == PartKind.Printable)
                {
                    List<KeyValuePair<string, string>> own = [.. parts[p].Settings];
                    Replace(own, ExtruderKey, null);
                    parts[p] = parts[p].WithSettings(own);
                }
            }
        }

        // 含工艺键时：生效配置（零件再叠物体设置）叠上候选，整体校验〔RC2 orca_bridge.cpp〕。只含 extruder 的不校验（原版同）。
        if (edit.HasProcessKeys)
        {
            var effective = new Dictionary<string, string>(baseMap(), StringComparer.Ordinal);
            if (part)
            {
                Overlay(effective, obj.Settings);
            }

            Overlay(effective, settings);
            if (SessionConfigValidation.FirstProblem(effective) is { } invalid)
            {
                return invalid;
            }
        }

        objects[edit.ObjectIndex] = obj.With(parts, part ? obj.Settings : settings);
        return null;
    }

    private static void Replace(List<KeyValuePair<string, string>> settings, string key, string? value)
    {
        settings.RemoveAll(kv => kv.Key == key);
        if (value is not null)
        {
            settings.Add(new(key, value));
        }
    }

    private static void Overlay(Dictionary<string, string> effective, IReadOnlyList<KeyValuePair<string, string>> settings)
    {
        foreach (KeyValuePair<string, string> kv in settings)
        {
            if (NativeOptionCodec.TryCanonicalize(kv.Key, kv.Value, out _, out _))
            {
                effective[kv.Key] = kv.Value;
            }
        }
    }

    private static string Text(int n) => n.ToString(CultureInfo.InvariantCulture);
}
