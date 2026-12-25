using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.Session;

/// <summary>
/// object-config：对象（部件下标 -1）或部件自身设置的补丁。只建候选，不发布；由调用方 CAS 换入。行为照原版〔RC2 orca_set_object_config_json、patch_object_settings〕：键按字节序处理（
/// 原版 JSON 对象为 std::map），null 删除覆盖；<c>extruder</c> 对象取 1..N、部件取 0..N（0 删除）；工艺键对象层收对象类与区域类键，部件层只收区域类键；改了工艺键时叠放后的生效配置须过整体校验（
/// <see cref="SessionConfigValidation"/>）；设对象 <c>extruder</c> 时删去各模型部件自身的 <c>extruder</c>；只有一个部件的对象设部件 <c>extruder</c> 时写到对象层（优于原
/// 版）。原版在补丁中途失败时已改过的键不回滚；这里全有或全无。
/// </summary>
public static class ObjectConfigEdit
{
    private const string ExtruderKey = "extruder";
    private const int MaxKeys = 5000;
    private const int MaxBytes = 1024 * 1024;
    private const int MaxValueBytes = 65536;

    private static readonly JsonWriterOptions CompactOptions = new() { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// 对 <paramref name="current"/> 的第 <paramref name="objectIndex"/> 个对象（<paramref name="volumeIndex"/> ≥ 0 时为其部件）应用 <paramref name="config"/>。
    /// 下标须已非负（-1 为对象本身）。成功时 <see cref="SessionOutcome.State"/> 为候选状态；补丁没有改变任何设置时为 <paramref name="current"/> 本身。
    /// </summary>
    public static SessionOutcome Apply(DocumentState current, int objectIndex, int volumeIndex, JsonElement config)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (objectIndex < 0 || objectIndex >= current.Objects.Length)
        {
            return SessionOutcome.Fail("InvalidArgument", "Object index outside the model");
        }

        DocumentObject obj = current.Objects[objectIndex];
        if (volumeIndex < -1 || volumeIndex >= obj.Volumes.Length)
        {
            return SessionOutcome.Fail("InvalidArgument", "Volume index outside the object");
        }

        if (config.ValueKind != JsonValueKind.Object)
        {
            return SessionOutcome.Fail("ConfigurationInvalid", "Object configuration must be a JSON object");
        }

        var patch = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty p in config.EnumerateObject())
        {
            patch[p.Name] = p.Value;
        }

        if (patch.Count == 0 || patch.Count > MaxKeys || CompactLength(patch) > MaxBytes)
        {
            return SessionOutcome.Fail("ConfigurationInvalid", "Object configuration exceeds its key/byte budget or has no options");
        }

        bool part = volumeIndex >= 0;
        ImmutableSortedDictionary<string, string> target = part ? obj.Volumes[volumeIndex].Config : obj.Config;
        ImmutableSortedDictionary<string, string>.Builder candidate = target.ToBuilder();
        ImmutableSortedDictionary<string, string>.Builder exact = (part ? obj.Volumes[volumeIndex].Exact : obj.Exact).ToBuilder();
        int filaments = MixedFilamentEdit.FilamentIdLimit(current.MixConfig); // 混色虚拟号同样可选（含读入时开关开的自动行，D-MIX-008）
        bool process = false;
        foreach (KeyValuePair<string, JsonElement> kv in patch)
        {
            string key = kv.Key;
            bool extruder = key == ExtruderKey;
            if (!extruder && !IsProcessKey(key, part))
            {
                return SessionOutcome.Fail("ConfigurationInvalid", "Unsupported object option: " + key);
            }

            // extruder 不收 null（部件写 "0" 删除；对象级没有删除写法）：同原版，有意不改。
            if (kv.Value.ValueKind == JsonValueKind.Null && !extruder)
            {
                candidate.Remove(key);
                exact.Remove(key);
                process = true;
                continue;
            }

            if (kv.Value.ValueKind != JsonValueKind.String)
            {
                return SessionOutcome.Fail("ConfigurationInvalid", "Object values must be serialized strings or null");
            }

            string text = kv.Value.GetString()!;
            if (Encoding.UTF8.GetByteCount(text) > MaxValueBytes || text.Contains('\0', StringComparison.Ordinal))
            {
                return SessionOutcome.Fail("ConfigurationInvalid", "Object value exceeds its byte budget or contains NUL");
            }

            if (extruder)
            {
                // 原版 std::from_chars：全串为十进制整数（可带负号，不收空白与正号）。
                if (!TryWholeInt(text, out int value) || value < (part ? 0 : 1) || value > filaments)
                {
                    return SessionOutcome.Fail("InvalidArgument", "extruder outside the available filament slots");
                }

                if (value == 0)
                {
                    candidate.Remove(key);
                }
                else
                {
                    candidate[key] = value.ToString(CultureInfo.InvariantCulture);
                }

                continue;
            }

            if (!NativeOptionCodec.TryCanonicalize(key, text, out string canonical, out _))
            {
                return SessionOutcome.Fail("ConfigurationInvalid", key + ": invalid value");
            }

            candidate[key] = canonical;
            if (NativeOptionCodec.KeepsExact(key, text, canonical))
            {
                exact[key] = text; // 原值另存，对外读出仍为规范写法
            }
            else
            {
                exact.Remove(key);
            }

            process = true;
        }

        ImmutableSortedDictionary<string, string> settings = candidate.ToImmutable();
        ImmutableSortedDictionary<string, string> exactSettings = exact.ToImmutable();
        if (process)
        {
            // 生效配置 = 会话配置（部件再叠对象设置）再叠候选，整体校验。各层都取原值（会话配置的原文表、对象 / 部件的原文表；导入的设置本是 3MF 原文），规范写法会舍入数值、折叠等值向量。
            ImmutableSortedDictionary<string, string>.Builder effective = current.Config.ExactMap.ToBuilder();
            if (part)
            {
                Overlay(effective, obj.ExactConfig);
            }

            Overlay(effective, NativeOptionCodec.WithExact(settings, exactSettings));

            if (SessionConfigValidation.FirstProblem(effective) is { } invalid)
            {
                return SessionOutcome.Fail("ConfigurationInvalid", invalid);
            }
        }

        DocumentObject next;
        if (part)
        {
            next = obj with { Volumes = obj.Volumes.SetItem(volumeIndex, obj.Volumes[volumeIndex] with { Config = settings, Exact = exactSettings }) };

            // 只有一个部件的对象：部件的 extruder 写到对象层，同原版 GUI 的写法。原版补丁路径写在部件上，存盘照写，重开时读入删去单零件的部件值，设置丢失。
            if (obj.Volumes.Length == 1 && settings.TryGetValue(ExtruderKey, out string? partExtruder))
            {
                next = next with
                {
                    Config = obj.Config.SetItem(ExtruderKey, partExtruder),
                    Volumes = next.Volumes.SetItem(volumeIndex, next.Volumes[volumeIndex] with { Config = settings.Remove(ExtruderKey) }),
                };
            }
        }
        else
        {
            next = obj with { Config = settings, Exact = exactSettings };
            if (patch.ContainsKey(ExtruderKey))
            {
                ImmutableArray<DocumentVolume>.Builder volumes = obj.Volumes.ToBuilder();
                for (int v = 0; v < volumes.Count; v++)
                {
                    if (volumes[v].Type == DocumentVolumeType.ModelPart && volumes[v].Config.ContainsKey(ExtruderKey))
                    {
                        volumes[v] = volumes[v] with { Config = volumes[v].Config.Remove(ExtruderKey) };
                    }
                }

                next = next with { Volumes = volumes.ToImmutable() };
            }
        }

        return SessionOutcome.Ok(current with { Objects = current.Objects.SetItem(objectIndex, next) });
    }

    /// <summary>对象 / 部件可设的工艺键：原版选项（非只读）且属区域类，对象层另收对象类。</summary>
    internal static bool IsProcessKey(string key, bool part) =>
        NativeOptionCodec.IsKnown(key) && (RegionKeyClasses.RegionKeys.Contains(key) || (!part && RegionKeyClasses.ObjectKeys.Contains(key)));

    /// <summary>叠上设置：只取读得成的原版选项，取原文（不换成规范写法，数值不舍入）；其余（结构键等）不进生效配置。</summary>
    private static void Overlay(ImmutableSortedDictionary<string, string>.Builder effective, ImmutableSortedDictionary<string, string> settings)
    {
        foreach (KeyValuePair<string, string> kv in settings)
        {
            if (NativeOptionCodec.TryCanonicalize(kv.Key, kv.Value, out _, out _))
            {
                effective[kv.Key] = kv.Value;
            }
        }
    }

    private static bool TryWholeInt(string text, out int value)
    {
        value = 0;
        if (text.Length == 0 || text[0] == '+' || char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1]))
        {
            return false;
        }

        return int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    private static int CompactLength(SortedDictionary<string, JsonElement> patch)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter w = new(buffer, CompactOptions))
        {
            w.WriteStartObject();
            foreach (KeyValuePair<string, JsonElement> kv in patch)
            {
                w.WritePropertyName(kv.Key);
                kv.Value.WriteTo(w);
            }

            w.WriteEndObject();
        }

        return buffer.WrittenCount;
    }
}
