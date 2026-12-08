using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using SlicerNet.Core.Config;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Export24;

/// <summary>2.4 导出的接线：取选项表、进程内读回，以及"先按现行格式存到临时文件、再导出"的总流程。</summary>
internal static class Snapmaker24Wiring
{
    /// <summary>
    /// 先由 <paramref name="save"/> 把工程按现行格式存到目标同目录的临时文件（返回 null 为成功，否则为失败的错误码与消息），
    /// 再导出到 <paramref name="target"/>；临时文件总会删去。
    /// </summary>
    public static Snapmaker24ExportResult Run(string target, bool overwrite, Snapmaker24ExportOptions options, PresetLibrary library, string? flushDataDir,
        Func<string, (string Code, string? Message)?> save, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(save);
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, "." + Path.GetFileNameWithoutExtension(target) + ".native-" + Guid.NewGuid().ToString("N") + ".3mf");
        try
        {
            if (save(temporary) is { } failed)
            {
                return new(failed.Code, null, failed.Message);
            }

            List<string> keys = Snapmaker24Export.SchemaKeys(temporary);
            foreach (string key in keys)
            {
                // 原版取选项表遇到不认识的键回 InvalidArgument "Unknown option: …"；u1tco_* 开关是 FullPrintConfig 成员，原版认得。
                if (!OptionSchema.IsKnown(key) && Switch(key) is null)
                {
                    return new("InvalidArgument", null, "Unknown option: " + key);
                }
            }

            var capabilities = new Snapmaker24Export.Capabilities(Schema(keys));
            return Snapmaker24Export.Export(temporary, target, overwrite, options, path => Read(path, library, flushDataDir, cancel), capabilities);
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    public static Snapmaker24ExportOptions Options(JsonElement o)
    {
        bool accept = o.TryGetProperty("acceptAdjustments", out JsonElement a) && a.ValueKind == JsonValueKind.True;
        int mode = o.TryGetProperty("filamentIdentity", out JsonElement f) && f.ValueKind == JsonValueKind.Number && f.TryGetInt32(out int m) ? m : 0;
        return new(accept, (FilamentIdentityMode)mode);
    }

    /// <summary>
    /// 新上下文（缺省配置）上这些键的选项表，形状同 <c>option-schema</c>。u1tco_* 开关 option-schema 不列（照原版全量模式），这里补条目：
    /// 标量、类型取开关目录、缺省取 FullPrintConfig 的缺省，不属于任何预设。
    /// </summary>
    private static JsonArray Schema(List<string> keys)
    {
        var input = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in SessionConfig.Defaults.Entries)
        {
            input[kv.Key] = kv.Value;
        }

        var known = new List<string>(keys.Count);
        foreach (string key in keys)
        {
            if (OptionSchema.IsKnown(key))
            {
                known.Add(key);
            }
        }

        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            OptionSchema.Write(w, known, input);
        }

        JsonArray schema = JsonNode.Parse(buffer.ToArray())!.AsArray();
        foreach (string key in keys)
        {
            if (!OptionSchema.IsKnown(key) && Switch(key) is { } s)
            {
                schema.Add((JsonNode)new JsonObject
                {
                    ["key"] = key,
                    ["type"] = s.Type,
                    ["is_vector"] = false,
                    ["nullable"] = false,
                    ["readonly"] = false,
                    ["preset"] = null,
                    ["default_value"] = s.Default,
                });
            }
        }

        return schema;
    }

    private static U1tcoSwitches.Switch? Switch(string key)
    {
        foreach (U1tcoSwitches.Switch s in U1tcoSwitches.All)
        {
            if (string.Equals(s.Key, key, StringComparison.Ordinal))
            {
                return s;
            }
        }

        return null;
    }

    /// <summary>
    /// 读回：在进程内按工程模式打开 <paramref name="path"/>（显示名固定 compatibility-check.3mf，不登记权威），
    /// 旧版四槽工程先把 filament_map 设为 1,2,3,4；配置或成员表不能恢复时回 Unsupported；否则按盘在文件中的次序取各盘的有效配置。
    /// </summary>
    private static Snapmaker24Readback Read(string path, PresetLibrary library, string? flushDataDir, CancellationToken cancel)
    {
        ProjectLoadOutcome loaded = ProjectLoad.Run(path, false, false, library, cancel, ProjectLoad.FreshOwnedRoot(), "compatibility-check.3mf");
        if (!loaded.Succeeded)
        {
            return new(loaded.ErrorCode, loaded.Message, null);
        }

        DocumentState state = loaded.State!;
        ProjectFacts facts = loaded.Facts!;
        string? ownedRoot = facts.OwnedRoot;
        try
        {
            if (Snapmaker24Export.HasLegacyPhysicalSlots(path))
            {
                // 这个隔离的读回权威按旧的隐含槽 → 头规则解释；导出的包与用户的现行权威都不改。
                using JsonDocument map = JsonDocument.Parse("{\"filament_map\":\"1,2,3,4\"}");
                ProjectEditOutcome mapped = ProjectConfigEdit.SetGlobal(state, facts, map.RootElement, flushDataDir);
                if (!mapped.Succeeded)
                {
                    return new(mapped.Code, mapped.Message, null);
                }

                state = mapped.State!;
                facts = mapped.Facts ?? facts;
            }

            ulong active = state.Plates.IsEmpty ? 0 : state.Plates[0].EntityId;
            using JsonDocument summary = JsonDocument.Parse(ProjectSummary.Write(state, facts, active, 0));
            JsonElement root = summary.RootElement;
            if (!root.GetProperty("configurationSupported").GetBoolean() || !root.GetProperty("membershipVerified").GetBoolean())
            {
                return new("Unsupported", "Compatibility export presets or plate membership could not be restored. "
                    + (root.TryGetProperty("importWarnings", out JsonElement warnings) ? warnings.GetRawText() : string.Empty), null);
            }

            var plates = new List<(int FileIndex, ulong Id)>();
            foreach (JsonElement plate in root.GetProperty("plates").EnumerateArray())
            {
                plates.Add((plate.GetProperty("fileIndex").GetInt32(), plate.GetProperty("id").GetUInt64()));
            }

            var configs = new List<JsonObject>(plates.Count);
            foreach ((_, ulong id) in System.Linq.Enumerable.OrderBy(plates, x => x.FileIndex))
            {
                if (ProjectLoad.PlateConfiguration(state, facts, id, out string code, out string? message) is not { } config)
                {
                    return new(code, message, null);
                }

                configs.Add(JsonNode.Parse(Encoding.UTF8.GetString(config.ToJson(serialized: true)))!.AsObject());
            }

            return new("Success", null, configs);
        }
        finally
        {
            ProjectLoad.DeleteOwned(ownedRoot);
            if (facts.OwnedRoot != ownedRoot)
            {
                ProjectLoad.DeleteOwned(facts.OwnedRoot);
            }
        }
    }
}
