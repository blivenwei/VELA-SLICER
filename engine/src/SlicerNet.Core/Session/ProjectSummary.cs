using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>工程摘要 JSON（project-open、project-summary 的 <c>summary</c>）。字段名与类型照原版，各层键按字节序写。应用读的字段全部给出；存档清单、内嵌预设、模型元数据与生成程序照原版从源包读（<see
/// cref="ProjectArchiveFacts"/>）；<c>configSubstitutions</c> 写空，<c>saveSupport</c> 照原版写只读，<c>snapshotSupport</c> 写 true；全局编辑层写在
/// <c>globalOverrides</c>。</summary>
public static class ProjectSummary
{
    private static readonly JsonWriterOptions Options = new() { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>写 <paramref name="state"/>（工程会话的当前状态）的摘要；<paramref name="activePlate"/> / <paramref name="selectionGeneration"/> 取自权威。</summary>
    public static byte[] Write(DocumentState state, ProjectFacts facts, ulong activePlate, ulong selectionGeneration)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        var buffer = new ArrayBufferWriter<byte>(64 * 1024);
        using (var w = new Utf8JsonWriter(buffer, Options))
        {
            bool supported = facts.ConfigurationSupported;
            // 带全局编辑层的全局有效配置（不含盘配置）；编辑层叠不上时按组合结果写（读回各盘配置时另报其错）。
            SessionConfig presetGlobal = ProjectLoad.Planned(facts, state.Config);
            SessionConfig effectiveGlobal = ProjectLoad.WithLayer(presetGlobal, facts.GlobalOverrides, out _) ?? presetGlobal;
            w.WriteStartObject();
            w.WriteNumber("activePlateId", activePlate);
            ProjectArchiveFacts archive = facts.Archive;
            w.WriteStartArray("assets");
            foreach (ProjectAsset a in archive.Assets)
            {
                w.WriteStartObject();
                w.WriteNumber("byteLength", a.ByteLength);
                w.WriteString("relativePath", a.RelativePath);
                w.WriteString("sha256", a.Sha256);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            AssemblySummary.Write(w, state, snake: false); // 本库扩展：独立装配模型
            w.WriteStartArray("configSubstitutions");
            w.WriteEndArray();
            w.WriteBoolean("configurationSupported", supported);
            if (supported)
            {
                // 全局有效配置：组合结果 + 全局编辑层（不含任何盘配置）。
                WriteComposed(w, "effectiveGlobalConfig", effectiveGlobal);
            }

            w.WriteStartArray("embeddedPresets");
            foreach (ProjectEmbeddedPreset e in archive.EmbeddedPresets)
            {
                w.WriteStartObject();
                WriteConfig(w, "config", e.Config, dropCalibration: false);
                w.WriteString("name", e.Name);
                w.WriteNumber("type", e.Type);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            WriteConfig(w, "globalConfig", facts.GlobalConfig, dropCalibration: false);
            w.WriteStartObject("globalOverrides");
            foreach (KeyValuePair<string, string> kv in facts.GlobalOverrides)
            {
                // 原版 config_json(global_overrides)：读入后的序列化写法。
                w.WriteString(kv.Key, NativeOptionCodec.TryCanonicalize(kv.Key, kv.Value, out string canonical, out _) ? canonical : kv.Value);
            }

            w.WriteEndObject();
            w.WriteStartArray("importWarnings");
            foreach (string warning in facts.ImportWarnings)
            {
                w.WriteRawValue(warning, skipInputValidation: true);
            }

            w.WriteEndArray();
            w.WriteBoolean("membershipVerified", facts.MembershipVerified);
            // metadata〔project_state.inc 317〕：model_info 读入时总会建，modelName / description / license / items 照写。
            w.WriteStartObject("metadata");
            w.WriteNumber("cadRecipeBytes", archive.CadRecipeBytes);
            w.WriteString("countryCode", archive.CountryCode);
            w.WriteString("description", archive.Description);
            w.WriteStartObject("items");
            foreach (KeyValuePair<string, string> kv in archive.MetadataItems)
            {
                w.WriteString(kv.Key, kv.Value);
            }

            w.WriteEndObject();
            w.WriteString("license", archive.License);
            w.WriteString("modelId", archive.ModelId);
            w.WriteString("modelName", archive.ModelName);
            w.WriteEndObject();
            if (supported)
            {
                w.WritePropertyName("mixedFilaments");
                MixedFilamentEdit.WritePalette(w, effectiveGlobal);
            }

            w.WriteStartArray("objects");
            foreach (DocumentObject o in state.Objects)
            {
                WriteObject(w, state, o, facts.ArchivePath, facts.LoadedIds);
            }

            w.WriteEndArray();
            w.WriteBoolean("opened", true);
            w.WriteStartArray("plates");
            var sourceIds = InstanceIndices(state);
            foreach (DocumentPlate p in state.Plates)
            {
                WritePlate(w, state, facts, p, sourceIds);
            }

            w.WriteEndArray();
            if (supported)
            {
                WriteComposed(w, "presetGlobalConfig", presetGlobal);
            }

            w.WriteString("projectUUID", facts.ProjectUuid);
            w.WriteNumber("revision", state.Revision);
            w.WriteStartObject("saveSupport");
            w.WriteStartArray("blockingReasons");
            w.WriteStringValue("phase1ReadAuthorityOnly");
            w.WriteEndArray();
            w.WriteBoolean("completeProject", false);
            w.WriteEndObject();
            w.WriteNumber("schemaVersion", 1);
            w.WriteNumber("selectionGeneration", selectionGeneration);
            if (supported && facts.HasProjectSettings && !state.Plates.IsEmpty)
            {
                // 每槽：去掉工程选项的全局编辑层是否改了该槽（layer_edits_slot），与第一块盘不带编辑层的组合比。
                SessionConfig firstComposed = ProjectLoad.Effective(state, facts, state.Plates[0], out _, out _, DocumentState.EmptySettings) ?? state.Config;
                int slots = state.Presets?.Sources?.Request.Filaments.Count ?? state.Config.FilamentCount;
                w.WriteStartArray("slotEdits");
                for (int i = 0; i < slots; i++)
                {
                    w.WriteBooleanValue(ProjectConfigEdit.LayerEditsSlot(facts.GlobalOverrides, firstComposed, i, excludeProjectOptions: true));
                }

                w.WriteEndArray();
            }

            w.WriteBoolean("snapshotSupport", true);
            w.WriteString("sourceArchiveSha256", facts.SourceArchiveSha256);
            w.WriteString("sourceFormat", "3mf");
            w.WriteString("sourcePath", facts.SourcePath);
            w.WriteStartObject("vendor");
            w.WriteString("fileVersion", archive.FileVersion);
            w.WriteBoolean("isBbl", archive.IsBbl);
            w.WriteBoolean("isOrca", archive.IsOrca);
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteObject(Utf8JsonWriter w, DocumentState state, DocumentObject o, string sourcePath, ImmutableDictionary<ulong, ulong> loadedIds)
    {
        w.WriteStartObject();
        WriteConfig(w, "config", o.Config, dropCalibration: false);
        // 本库扩展：原版 is_cut()，切割对象上"替换为 STL""从磁盘重新加载"不可用。
        w.WriteBoolean("cut", CutModelEdit.IsCutObject(state, o));
        // 本库扩展：无贴花为空串，否则为贴花派生输入哈希（按物体记忆）；应用据此判断要不要重导有效涂色。
        w.WriteString("decalKey", o.Decals.IsDefaultOrEmpty ? string.Empty : DecalDerivation.InputHash(o));
        // 本库扩展：贴花记录里上面那个哈希没有盖住的字段；应用据此在撤销 / 重做时比较并重放贴花的记录。
        DecalEdit.WriteSummary(w, o);
        w.WriteNumber("id", o.Id);
        w.WriteStartArray("instances");
        foreach (DocumentInstance i in o.Instances)
        {
            w.WriteStartObject();
            // 本库扩展：原版 auto-drop 标记，应用据此在本地估落床。
            w.WriteBoolean("autoDrop", i.AutoDrop);
            w.WriteNumber("id", i.Id);
            // model_settings 盘记录的 identify_id；载入后新建的实例为 0。
            w.WriteNumber("loadedId", loadedIds.TryGetValue(i.Id, out ulong loaded) ? loaded : i.LoadedId);
            w.WriteBoolean("printable", i.Printable);
            WriteTransform(w, i.Transform);
            // 本库扩展：装配视图里的实例矩阵（缩放随打印变换）与 offset_to_assembly。
            WriteTransform(w, AssemblePose.Instance(i), "assembleTransform");
            SceneSummaryWriter.WriteOffset(w, i.OffsetToAssembly, "offsetToAssembly");
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteStartArray("layerHeightProfile");
        if (!o.LayerHeightProfile.IsDefault)
        {
            foreach (double d in o.LayerHeightProfile)
            {
                w.WriteNumberValue(d);
            }
        }

        w.WriteEndArray();
        // 高度范围段数（原版 layer_config_ranges.size()）；未解析的对象（风格 B）为 0。段本身为本库扩展 layerRanges。
        w.WriteNumber("layerRangeCount", o.LayerRanges?.Length ?? 0);
        LayerRangesEdit.WriteSummary(w, o);
        w.WriteString("name", o.Name);
        w.WriteStartArray("volumes");
        foreach (DocumentVolume v in o.Volumes)
        {
            int painted = 0;
            if (!v.PaintColor.IsDefault)
            {
                foreach (string? s in v.PaintColor)
                {
                    if (!string.IsNullOrEmpty(s))
                    {
                        painted++;
                    }
                }
            }

            w.WriteStartObject();
            w.WriteString("annotationKey", AnnotationKey(v));
            WriteConfig(w, "config", v.Config, dropCalibration: false);
            w.WriteNumber("id", v.Id);
            // 本库扩展：网格内容键，应用据此只重读网格变了的零件。
            w.WriteString("meshKey", MeshKey(v.Mesh));
            w.WriteString("name", v.Name);
            w.WriteNumber("paintedFacetCount", painted);
            // 本库扩展：部件的来源文件，没有来源（含清空的）为空串；sourcePath 不变。
            w.WriteString("sourceFile", v.SourceCleared ? string.Empty : v.SourceFile ?? string.Empty);
            // 本库扩展：原版 source.is_converted_from_inches / is_converted_from_meters，右键菜单单位换算四行的条件。
            w.WriteBoolean("sourceInInches", v.SourceInInches);
            w.WriteBoolean("sourceInMeters", v.SourceInMeters);
            w.WriteString("sourcePath", v.SourceCleared ? string.Empty : v.SourceFile ?? sourcePath);
            WriteTransform(w, v.Transform);
            WriteTransform(w, AssemblePose.Volume(v), "assembleTransform"); // 本库扩展
            w.WriteNumber("triangleCount", v.Mesh.TriangleCount);
            w.WriteNumber("type", (int)v.Type);
            w.WriteNumber("vertexCount", v.Mesh.VertexCount);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    /// <summary>
    /// 盘记录的 G 代码 / 盘图路径：原版读入时拼成解包目录下的路径（<c>m_backup_path + "/" + 相对路径</c>，解包目录为 <c>&lt;自有副本目录&gt;/native-unpack</c>）；
    /// 空串照旧。没有自有副本目录时用记录的相对路径。
    /// </summary>
    private static string Unpacked(ProjectFacts facts, string? relative) =>
        string.IsNullOrEmpty(relative) ? string.Empty : facts.OwnedRoot is { } root ? root + "/native-unpack/" + relative : relative;

    private static void WritePlate(Utf8JsonWriter w, DocumentState state, ProjectFacts facts, DocumentPlate p, Dictionary<ulong, int> indices)
    {
        ProjectPlatePlan? plan = facts.Plates.GetValueOrDefault(p.EntityId);
        w.WriteStartObject();
        w.WriteStartObject("artifactState");
        w.WriteBoolean("currentRevisionPrintable", false);
        w.WriteString("gcodePath", Unpacked(facts, plan?.GcodePath));
        w.WriteBoolean("importedSliceValid", false);
        w.WriteString("thumbnailPath", Unpacked(facts, plan?.ThumbnailPath));
        w.WriteEndObject();
        WriteConfig(w, "config", p.Config, dropCalibration: false);
        // 逐层自定义 G-code：各条 {printZ, type, extruder, color, extra}，nlohmann 对象键按字节序。
        w.WriteStartArray("customGcode");
        foreach (SlicerNet.Core.Mdl.CustomGcodeItem g in p.CustomGcodes?.Items ?? [])
        {
            w.WriteStartObject();
            w.WriteString("color", g.Color);
            w.WriteString("extra", g.Extra);
            w.WriteNumber("extruder", g.Extruder);
            w.WriteNumber("printZ", g.PrintZ);
            w.WriteNumber("type", g.Type);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteNumber("fileIndex", plan?.FileIndex ?? 0);
        w.WriteNumber("id", p.EntityId);
        w.WriteBoolean("locked", p.Locked);
        w.WriteStartArray("members");
        // 文字新建、切割、拆成对象新建的实例：成员的 identify_id 为其 loaded_id。
        var created = new Dictionary<ulong, ulong>();
        foreach (DocumentObject o in state.Objects)
        {
            foreach (DocumentInstance i in o.Instances)
            {
                if (i.LoadedId != 0)
                {
                    created[i.Id] = i.LoadedId;
                }
            }
        }

        foreach ((ulong objectId, ulong instanceId) in p.Members ?? [])
        {
            int index = indices.GetValueOrDefault(instanceId);
            int sourceObject = facts.SourceObjectIds.GetValueOrDefault(instanceId);
            w.WriteStartObject();
            w.WriteNumber("identifyId", facts.LoadedIds.TryGetValue(instanceId, out ulong identify) ? identify : created.GetValueOrDefault(instanceId));
            w.WriteNumber("instanceId", instanceId);
            w.WriteNumber("objectId", objectId);
            w.WriteNumber("sourceInstanceIndex", index);
            w.WriteNumber("sourceObjectId", sourceObject);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteString("name", p.Name);
        w.WriteStartArray("origin");
        w.WriteNumberValue(plan?.OriginX ?? 0);
        w.WriteNumberValue(plan?.OriginY ?? 0);
        w.WriteNumberValue(0.0);
        w.WriteEndArray();
        w.WriteString("originSource", "legacyPartPlateGridV1");
        if (facts.ConfigurationSupported && facts.HasProjectSettings)
        {
            // 每头工艺来源（原版 full_config_for_print 的 sources）：取该盘组合的预设选择元数据。
            w.WriteStartArray("processSources");
            if (plan?.ResolvedJson is { } resolved && !facts.BundleCloned)
            {
                using JsonDocument doc = JsonDocument.Parse(resolved);
                if (doc.RootElement.TryGetProperty("processSources", out JsonElement rows) && rows.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement r in rows.EnumerateArray())
                    {
                        w.WriteStartObject();
                        w.WriteBoolean("derived", r.TryGetProperty("derived", out JsonElement d) && d.ValueKind == JsonValueKind.True);
                        w.WriteNumber("head", r.TryGetProperty("head", out JsonElement h) && h.TryGetInt32(out int head) ? head : 0);
                        w.WriteString("preset", r.TryGetProperty("preset", out JsonElement n) && n.ValueKind == JsonValueKind.String ? n.GetString() : string.Empty);
                        w.WriteEndObject();
                    }
                }
            }

            w.WriteEndArray();
        }

        w.WriteEndObject();
    }

    private static Dictionary<ulong, int> InstanceIndices(DocumentState state)
    {
        var map = new Dictionary<ulong, int>();
        foreach (DocumentObject o in state.Objects)
        {
            for (int i = 0; i < o.Instances.Length; i++)
            {
                map[o.Instances[i].Id] = i;
            }
        }

        return map;
    }

    /// <summary>部件的涂色内容键（照 RC2 <c>model_annotation_sha256</c>）：四个通道（多色、支撑、接缝、模糊皮肤）依次写通道号、待细分三角形数、各（三角形号、位流起点）、位流长度与各位（每位一字节），整数为 8
    /// 字节小端；位流按原版 <c>set_triangle_from_string</c> 从每个三角形的十六进制串倒序展开（每字符低位在前 4 位）。</summary>
    internal static string AnnotationKey(DocumentVolume v)
    {
        // 按涂色数据对象记忆（性能：大模型每次摘要约 0.3 s 都花在这里）：会话状态不可变，多色通道的底层数组与其余通道的不可变表一旦建出不再改，引用相同即内容相同；
        // 任一通道变了就换新对象，自然不命中。
        object paint = v.PaintColor.IsDefault ? NoPaint : (object?)System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsArray(v.PaintColor) ?? NoPaint;
        return AnnotationKeys.GetValue(v.OtherPaint, static _ => new()).GetValue(paint, _ => ComputeAnnotationKey(v));
    }

    private static readonly object NoPaint = new();

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, System.Runtime.CompilerServices.ConditionalWeakTable<object, string>> AnnotationKeys = new();

    private static string ComputeAnnotationKey(DocumentVolume v)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] number = new byte[8];
        void Number(ulong value)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(number, value);
            hash.AppendData(number);
        }

        ImmutableArray<string?> none = [];
        ImmutableArray<string?>[] channels =
        [
            v.PaintColor.IsDefault ? none : v.PaintColor,
            v.OtherPaint.GetValueOrDefault("paint_supports", none),
            v.OtherPaint.GetValueOrDefault("paint_seam", none),
            v.OtherPaint.GetValueOrDefault("paint_fuzzy_skin", none),
        ];
        var split = new List<(ulong Triangle, ulong Start)>();
        var bits = new List<byte>();
        for (int c = 0; c < channels.Length; c++)
        {
            split.Clear();
            bits.Clear();
            ImmutableArray<string?> strings = channels[c].IsDefault ? none : channels[c];
            for (int t = 0; t < strings.Length; t++)
            {
                if (string.IsNullOrEmpty(strings[t]))
                {
                    continue;
                }

                split.Add(((ulong)t, (ulong)bits.Count));
                string s = strings[t]!;
                for (int k = s.Length - 1; k >= 0; k--)
                {
                    char ch = s[k];
                    int dec = ch is >= '0' and <= '9' ? ch - '0' : ch is >= 'A' and <= 'F' ? 10 + ch - 'A' : 0;
                    for (int b = 0; b < 4; b++)
                    {
                        bits.Add((byte)((dec >> b) & 1));
                    }
                }
            }

            Number((ulong)c);
            Number((ulong)split.Count);
            foreach ((ulong tri, ulong start) in split)
            {
                Number(tri);
                Number(start);
            }

            Number((ulong)bits.Count);
            if (bits.Count > 0)
            {
                hash.AppendData(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(bits));
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>
    /// 组合配置（原版逐键 <c>serialize()</c>，不是 <c>opt_serialize</c>）：各项相同即写一个值的键（线宽等 scalar_when_uniform）照组合时的项数逐项写
    /// （原版 serialize 不收成一个值）；其余键为规范写法。
    /// </summary>
    private static void WriteComposed(Utf8JsonWriter w, string name, SessionConfig config)
    {
        ImmutableSortedDictionary<string, string> exact = config.ExactMap;
        ImmutableSortedDictionary<string, string> map = config.Map;
        // 机器校准键不进会话配置（只经 tco_set_machine_calibration 注入）；原版组合结果带它（FullPrintConfig 的键，读工程时为缺省空值）。
        // coString，定义缺省为空串；不在 NativeOptionCodec 的键表中，configure 单独拒收。
        if (!map.ContainsKey(SessionConfig.CalibrationKey))
        {
            map = map.Add(SessionConfig.CalibrationKey, string.Empty);
        }

        w.WriteStartObject(name);
        foreach (KeyValuePair<string, string> kv in map)
        {
            w.WriteString(kv.Key, SessionConfig.Serialized(kv.Key, kv.Value, exact.TryGetValue(kv.Key, out string? raw) ? raw : null));
        }

        w.WriteEndObject();
    }

    private static void WriteConfig(Utf8JsonWriter w, string name, ImmutableSortedDictionary<string, string> config, bool dropCalibration)
    {
        w.WriteStartObject(name);
        foreach (KeyValuePair<string, string> kv in config)
        {
            if (dropCalibration && kv.Key == SessionConfig.CalibrationKey)
            {
                continue;
            }

            w.WriteString(kv.Key, kv.Value);
        }

        w.WriteEndObject();
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DocumentMesh, string> MeshKeys = new();

    /// <summary>网格内容键：部件本地坐标的 binary64 原始位（按顶点次序）接三角形下标（int32 小端）的 SHA-256 小写十六进制；按网格对象记忆（会话网格不可变），同一网格只算一次。</summary>
    internal static string MeshKey(DocumentMesh mesh) => MeshKeys.GetValue(mesh, static m =>
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> count = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(count, m.CoordinatesMm.LongLength);
        hash.AppendData(count);
        hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(m.CoordinatesMm.AsSpan()));
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(count, m.Triangles.LongLength);
        hash.AppendData(count);
        hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(m.Triangles.AsSpan()));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    });

    private static void WriteTransform(Utf8JsonWriter w, Affine34 m, string name = "transform")
    {
        w.WriteStartArray(name);
        w.WriteNumberValue(m.A00);
        w.WriteNumberValue(m.A01);
        w.WriteNumberValue(m.A02);
        w.WriteNumberValue(m.A03);
        w.WriteNumberValue(m.A10);
        w.WriteNumberValue(m.A11);
        w.WriteNumberValue(m.A12);
        w.WriteNumberValue(m.A13);
        w.WriteNumberValue(m.A20);
        w.WriteNumberValue(m.A21);
        w.WriteNumberValue(m.A22);
        w.WriteNumberValue(m.A23);
        w.WriteNumberValue(0.0);
        w.WriteNumberValue(0.0);
        w.WriteNumberValue(0.0);
        w.WriteNumberValue(1.0);
        w.WriteEndArray();
    }
}
