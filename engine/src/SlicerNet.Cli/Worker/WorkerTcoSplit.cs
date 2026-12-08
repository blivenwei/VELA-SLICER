using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SlicerNet.Core.Config;
using SlicerNet.Core.Machine;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker;

/// <summary>
/// <c>slice</c> 请求的 <c>tco</c> 子对象：覆盖并入配置、出厂表交引擎 <c>--machine-calibration</c>，开关与出厂表由引擎判。
/// 原版怎么做〔照 U1-TCO <c>TcoSliceRequest</c>、<c>PrepareTco</c>〕：先核形状（覆盖须为值全是字符串的扁平对象、不得含 <c>u1tco_machine_calibration</c>；
/// <c>calibrationBase</c> 须为不含 materials 的 <c>tco.calibration/1</c>；materials 须有 calibrationBase），不合即报错（本库照回 InvalidArgument）；
/// materials 的指纹由 Worker 按作业输入配置求出填入，与出厂表合成后交引擎（<see cref="Compose"/>）；
/// 覆盖在 configurationJson 之后写入（覆盖为准）；出厂表经 <c>tco_set_machine_calibration</c> 写入并只收紧五个间隙键。
/// 出厂表经这五个键、S7 时间模型与 TCO 头的固件标签影响输出。
/// </summary>
internal static class WorkerTcoSplit
{
    private static readonly string[] Members = ["calibrationBase", "calibrationBaseSha256", "materials", "configurationOverridesJson", "sessionId"];

    internal sealed record Input(IReadOnlyList<KeyValuePair<string, string>> Overrides, JsonElement? Calibration, JsonObject? Materials = null);

    internal sealed record Composed(string Json, string Sha256, IReadOnlyList<(int Filament, string Sha256)> Fingerprints);

    private const string UnboundEntrySha256 = "0000000000000000000000000000000000000000000000000000000000000000";

    public static SliceVerdict? Read(JsonElement tco, out Input? input)
    {
        input = null;
        try
        {
            return ReadShape(tco, out input);
        }
        catch (InvalidOperationException)
        {
            // 读不出的字符串或成员名（转义的孤立代理项）。
            input = null;
            return Deferred("tco", "tco has an unreadable string or member name");
        }
    }

    private static SliceVerdict? ReadShape(JsonElement tco, out Input? input)
    {
        input = null;
        if (tco.ValueKind != JsonValueKind.Object)
        {
            return Deferred("tco", "tco is not an object");
        }

        foreach (JsonProperty p in tco.EnumerateObject())
        {
            if (Array.IndexOf(Members, p.Name) < 0)
            {
                return Deferred(p.Name, "tco member " + p.Name + " is not known");
            }
        }

        // 不读的两项也照原版的类型核对：sessionId 为 Guid（不可为 null），calibrationBaseSha256 为字符串或 null；不合时原版反序列化即失败。
        if (tco.TryGetProperty("sessionId", out JsonElement session)
            && (session.ValueKind != JsonValueKind.String || !Guid.TryParseExact(session.GetString(), "D", out _)))
        {
            return Deferred("sessionId", "tco sessionId is not a GUID");
        }

        if (tco.TryGetProperty("calibrationBaseSha256", out JsonElement sha) && sha.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
        {
            return Deferred("calibrationBaseSha256", "tco calibrationBaseSha256 is not a string");
        }

        var overrides = new List<KeyValuePair<string, string>>();
        if (tco.TryGetProperty("configurationOverridesJson", out JsonElement o) && o.ValueKind != JsonValueKind.Null)
        {
            if (o.ValueKind != JsonValueKind.String)
            {
                return Deferred("configurationOverridesJson", "configurationOverridesJson is not a string");
            }

            string text = o.GetString()!;
            if (!string.IsNullOrWhiteSpace(text))
            {
                string? bad = ReadOverrides(text, overrides);
                if (bad is not null)
                {
                    return Deferred("configurationOverridesJson", bad);
                }
            }
        }

        JsonElement? calibration = null;
        if (tco.TryGetProperty("calibrationBase", out JsonElement c) && c.ValueKind != JsonValueKind.Null)
        {
            calibration = c.Clone();
            if (c.ValueKind != JsonValueKind.Object || !c.TryGetProperty("schema", out JsonElement schema)
                || schema.ValueKind != JsonValueKind.String || schema.GetString() != "tco.calibration/1")
            {
                return Refused(MessageTable.Text("E-TCO-SLICE.base_schema"));
            }

            if (c.TryGetProperty("materials", out _))
            {
                return Refused(MessageTable.Text("E-TCO-SLICE.base_materials"));
            }
        }

        JsonObject? materials = null;
        if (tco.TryGetProperty("materials", out JsonElement m) && m.ValueKind != JsonValueKind.Null)
        {
            if (calibration is null)
            {
                return Refused(MessageTable.Text("E-TCO-SLICE.materials_base"));
            }

            materials = JsonNode.Parse(m.GetRawText()) as JsonObject;
            if (materials is null || materials["entries"] is not JsonArray entries || materials["bindings"] is not JsonArray bindings)
            {
                return Refused(MessageTable.Text("E-TCO-SLICE.materials_arrays"));
            }

            foreach (JsonNode? entry in entries)
            {
                if (entry is not JsonObject e || e["profile_identity"] is not JsonObject identity)
                {
                    return Refused(MessageTable.Text("E-TCO-SLICE.identity"));
                }

                if (identity.ContainsKey("effective_profile_sha256"))
                {
                    return Refused(MessageTable.Text("E-TCO-SLICE.sha_present"));
                }
            }

            foreach (JsonNode? binding in bindings)
            {
                if (binding is not JsonObject b || b["filament"] is not JsonValue f || !f.TryGetValue(out long index) || index is < 0 or > uint.MaxValue
                    || b["material_key"] is not JsonValue)
                {
                    return Refused(MessageTable.Text("E-TCO-SLICE.binding"));
                }
            }
        }

        input = new Input(overrides, calibration, materials);
        return null;
    }

    /// <summary>覆盖只许 <c>u1tco_*</c> 开关（本库认识的键）；其余写法交原版。返回不合的原因，合格时 null。</summary>
    private static string? ReadOverrides(string text, List<KeyValuePair<string, string>> overrides)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return "configurationOverridesJson is not a flat object of strings";
            }

            foreach (JsonProperty p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String)
                {
                    return "configurationOverridesJson is not a flat object of strings";
                }

                if (string.Equals(p.Name, ConfigTables.MachineCalibration, StringComparison.Ordinal))
                {
                    return ConfigTables.MachineCalibration + " must not be overridden";
                }

                if (!ConfigTables.IsU1tco(p.Name) || !KeyRegistry.TryGet(p.Name, out _))
                {
                    return "override key " + p.Name + " is not a known u1tco_* switch";
                }

                overrides.Add(new KeyValuePair<string, string>(p.Name, p.Value.GetString()!));
            }
        }
        catch (JsonException)
        {
            return "configurationOverridesJson is not valid JSON";
        }

        return null;
    }

    /// <summary>
    /// 覆盖写在 configurationJson 之上（同名键改值，新键追加在末尾），与原版先写配置、再写覆盖的结果相同。
    /// 配置不是 JSON 对象时原样返回（随后的缺键核对判它）。
    /// </summary>
    public static byte[] Merge(byte[] config, IReadOnlyList<KeyValuePair<string, string>> overrides)
    {
        if (overrides.Count == 0)
        {
            return config;
        }

        var last = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in overrides)
        {
            last[kv.Key] = kv.Value;
        }

        try
        {
            using var doc = JsonDocument.Parse(config);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return config;
            }

            using var buffer = new MemoryStream(config.Length + 64 * last.Count);
            using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                w.WriteStartObject();
                var written = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonProperty p in doc.RootElement.EnumerateObject())
                {
                    if (last.TryGetValue(p.Name, out string? value))
                    {
                        if (written.Add(p.Name))
                        {
                            w.WriteString(p.Name, value);
                        }

                        continue;
                    }

                    p.WriteTo(w);
                }

                foreach (KeyValuePair<string, string> kv in overrides)
                {
                    if (written.Add(kv.Key))
                    {
                        w.WriteString(kv.Key, last[kv.Key]);
                    }
                }

                w.WriteEndObject();
            }

            return buffer.ToArray();
        }
        catch (JsonException)
        {
            return config;
        }
    }

    /// <summary>
    /// 合成交引擎的标定表〔照原版 ApplyTcoCalibration〕：出厂表（深拷贝）加 materials 块，各绑定耗材的指纹按作业输入配置
    /// （原版全部缺省叠上 configurationJson 与任务覆盖，即原版新 context 写入后的配置；读法同引擎，见 M4Inputs.InputConfigOf）由 <see cref="FilamentSettingsFingerprint"/> 求，填入条目的
    /// <c>effective_profile_sha256</c>（一条目绑定到指纹不同的耗材时 ConfigurationInvalid；未绑定条目填全零）。成功时返回合成结果，否则 <paramref name="refused"/> 为错误应答。
    /// </summary>
    public static Composed? Compose(Input input, byte[] config, out SliceVerdict? refused)
    {
        refused = null;
        if (input.Calibration is not JsonElement baseTable)
        {
            return null;
        }

        var calibration = (JsonObject)JsonNode.Parse(baseTable.GetRawText())!;
        var fingerprints = new List<(int, string)>();
        if (input.Materials is { } source)
        {
            // 作业输入配置：configurationJson（已叠任务覆盖，值全为字符串，缺键核对已过）叠在原版全部缺省上，读法与引擎核对绑定时相同
            // （M4Inputs.InputConfigOf：读不成的键取缺省），两处求得的指纹因此一致；配置本身的合法性仍由引擎判。
            var raw = new List<KeyValuePair<string, string>>();
            using (JsonDocument doc = JsonDocument.Parse(config))
            {
                foreach (JsonProperty p in doc.RootElement.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.String)
                    {
                        raw.Add(new KeyValuePair<string, string>(p.Name, p.Value.GetString()!));
                    }
                }
            }

            SessionConfig cfg = SessionConfig.FromFileConfig(raw, [], out _);

            var materials = (JsonObject)source.DeepClone();
            var bindings = new List<(int Filament, string? Key)>();
            foreach (JsonNode? b in (JsonArray)materials["bindings"]!)
            {
                bindings.Add(((int)b!["filament"]!.GetValue<long>(), b["material_key"] is JsonValue k && k.TryGetValue(out string? key) ? key : null));
            }

            var sha = new Dictionary<int, string>();
            foreach (int filament in bindings.Select(b => b.Filament).Distinct().Order())
            {
                try
                {
                    sha[filament] = FilamentSettingsFingerprint.Sha256(FilamentSettingsFingerprint.Canonical(cfg, filament));
                }
                catch (FilamentSettingsException ex)
                {
                    MessageText detail = MessageTable.Text(ex.Code, [.. ex.Args.Select(a => new MessageArg(a.Name, a.Value))]);
                    refused = Reply("InvalidArgument", MessageTable.Text("E-TCO-SLICE.fingerprint", ("filament", filament.ToString(CultureInfo.InvariantCulture)), ("detail", detail.Text)).Text);
                    return null;
                }

                fingerprints.Add((filament, sha[filament]));
            }

            foreach (JsonObject entry in ((JsonArray)materials["entries"]!).Cast<JsonObject>())
            {
                string? key = entry["material_key"] is JsonValue k && k.TryGetValue(out string? text) ? text : null;
                string[] bound = key is null ? [] : bindings.Where(b => b.Key == key).Select(b => sha[b.Filament]).Distinct().ToArray();
                if (bound.Length > 1)
                {
                    refused = Reply("ConfigurationInvalid", MessageTable.Text("E-TCO-SLICE.entry_settings", ("key", key)).Text);
                    return null;
                }

                ((JsonObject)entry["profile_identity"]!)["effective_profile_sha256"] = bound.Length == 1 ? bound[0] : UnboundEntrySha256;
            }

            calibration["materials"] = materials;
        }

        string json = calibration.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        string digest = Convert.ToHexStringLower(SHA256.HashData(new UTF8Encoding(false).GetBytes(json)));
        return new Composed(json, digest, fingerprints);
    }

    private static SliceVerdict Refused(MessageText text) => Reply("InvalidArgument", text.Text);

    private static SliceVerdict Reply(string code, string message) =>
        new(SliceClass.R3, null, [new WorkerReason("input", code, "tco", message)], message) { ReplyCode = code };

    private static SliceVerdict Deferred(string value, string message) =>
        new(SliceClass.R1, null, [new WorkerReason("dynamic", WorkerSliceJob.TcoDeferred, value, message)]);

}
