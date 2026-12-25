using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>
/// 模型模式场景摘要（<c>scene</c> 命令 data）。键序：原版用 nlohmann::json（std::map），对象键按字节序排列，这里逐层按同一顺序硬写；输出只依赖状态，确定可复现。
/// </summary>
public static class SceneSummaryWriter
{
    private static readonly JsonWriterOptions Options = new()
    {
        Indented = false,
        // 原版 dump() 原样输出 UTF-8，不转义非 ASCII。
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static byte[] Write(DocumentState s)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter w = new(buffer, Options))
        {
            PlateLayout? layout = PlateLayout.TryCreate(s.Config, s.Plates.Length);
            w.WriteStartObject();
            AssemblySummary.Write(w, s, snake: true); // 本库扩展：独立装配模型

            // 混色调色板（照 RC2 bridge_mixed_palette）：启用的配方行；无定义时为 []。
            w.WritePropertyName("mixedFilaments");
            MixedFilamentEdit.WritePalette(w, s.MixConfig, s.MixSwitchAdded); // 读入时开关开的模型文档带自动行（D-MIX-008）

            w.WriteStartArray("objects");
            foreach (DocumentObject o in s.Objects)
            {
                WriteObject(w, s, o);
            }

            w.WriteEndArray();
            w.WriteNumber("plate_index", s.PlateIndex);
            if (layout is not null)
            {
                w.WritePropertyName("plates");
                WritePlates(w, s, layout);
            }

            w.WriteNumber("schema_version", 1);
            w.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteObject(Utf8JsonWriter w, DocumentState s, DocumentObject o)
    {
        int objectExtruder = Math.Max(1, ExtruderSetting(o.Config));
        w.WriteStartObject();
        WriteConfig(w, "config", o.Config);
        // 本库扩展：原版 is_cut()，切割对象上"替换为 STL""从磁盘重新加载"不可用。
        w.WriteBoolean("cut", CutModelEdit.IsCutObject(s, o));
        w.WriteNumber("extruder", objectExtruder);
        w.WriteStartArray("instances");
        foreach (DocumentInstance i in o.Instances)
        {
            w.WriteStartObject();
            w.WriteNumber("instance_id", i.Id);
            // 原版不输出 printable（应用 OrientTools 缺省视为可打印），照原版不写。
            // 本库扩展：不可打印的实例写 printable: false，供右键菜单 Printable 的勾选状态；可打印时照原版不写。
            if (!i.Printable)
            {
                w.WriteBoolean("printable", false);
            }

            WriteTransform(w, i.Transform);
            // 本库扩展：装配视图里的实例矩阵（缩放随打印变换）与 offset_to_assembly。
            WriteTransform(w, AssemblePose.Instance(i), "assemble_transform");
            WriteOffset(w, i.OffsetToAssembly, "offset_to_assembly");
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
        LayerRangesEdit.WriteSummary(w, o); // 本库扩展
        w.WriteString("name", o.Name);
        w.WriteNumber("object_id", o.Id);
        w.WriteStartArray("volumes");
        foreach (DocumentVolume v in o.Volumes)
        {
            int own = ExtruderSetting(v.Config);
            int effective = v.Type == DocumentVolumeType.ModelPart ? (own > 0 ? own : objectExtruder) : -1;
            w.WriteStartObject();
            WriteConfig(w, "config", v.Config);
            w.WriteNumber("extruder", effective);
            w.WriteNumber("extruder_override", own);
            // 原版 material_id 未设时为空串；SliceCore 不保存材质 id。
            w.WriteString("material_id", string.Empty);
            // 本库扩展：网格内容键，同工程摘要 volumes[].meshKey（ProjectSummary.MeshKey，按网格对象记忆）；应用据此判断编辑后零件网格是否要重读。
            w.WriteString("mesh_key", ProjectSummary.MeshKey(v.Mesh));
            w.WriteString("name", v.Name);
            // 本库扩展：部件的来源文件，没有来源（含清空的）为空串。
            w.WriteString("source_file", v.SourceCleared ? string.Empty : v.SourceFile ?? string.Empty);
            // 本库扩展：原版 source.is_converted_from_inches / is_converted_from_meters，右键菜单单位换算四行的条件。
            w.WriteBoolean("source_in_inches", v.SourceInInches);
            w.WriteBoolean("source_in_meters", v.SourceInMeters);
            w.WriteNumber("triangle_count", v.Mesh.TriangleCount);
            WriteTransform(w, v.Transform);
            WriteTransform(w, AssemblePose.Volume(v), "assemble_transform"); // 本库扩展：装配视图里零件相对实例的矩阵
            w.WriteNumber("type", (int)v.Type);
            w.WriteNumber("vertex_count", v.Mesh.VertexCount);
            w.WriteNumber("volume_id", v.Id);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void WritePlates(Utf8JsonWriter w, DocumentState s, PlateLayout layout)
    {
        List<(int O, int I)>[] members = new List<(int O, int I)>[layout.PlateCount];
        for (int k = 0; k < members.Length; k++)
        {
            members[k] = [];
        }

        List<(int O, int I)> unassigned = [];
        for (int o = 0; o < s.Objects.Length; o++)
        {
            DocumentObject obj = s.Objects[o];
            for (int i = 0; i < obj.Instances.Length; i++)
            {
                int? k = layout.PlateOf(obj, obj.Instances[i]);
                (k is int plate ? members[plate] : unassigned).Add((o, i));
            }
        }

        w.WriteStartObject();
        w.WriteStartArray("bedMax");
        w.WriteNumberValue(layout.BedMax.X);
        w.WriteNumberValue(layout.BedMax.Y);
        w.WriteEndArray();
        w.WriteStartArray("bedMin");
        w.WriteNumberValue(layout.BedMin.X);
        w.WriteNumberValue(layout.BedMin.Y);
        w.WriteEndArray();
        w.WriteNumber("columns", layout.Columns);
        w.WriteNumber("plateCount", layout.PlateCount);
        w.WriteStartArray("plates");
        for (int k = 0; k < layout.PlateCount; k++)
        {
            DocumentPlate? record = k < s.Plates.Length ? s.Plates[k] : null;
            (double ox, double oy, double oz) = layout.Origin(k);
            w.WriteStartObject();
            WriteConfig(w, "config", record?.Config ?? DocumentState.EmptySettings);
            w.WriteNumber("index", k);
            w.WriteBoolean("locked", record?.Locked ?? false);
            w.WritePropertyName("members");
            WriteMembers(w, s, members[k]);
            w.WriteString("name", record?.Name ?? string.Empty);
            w.WriteStartArray("origin");
            w.WriteNumberValue(ox);
            w.WriteNumberValue(oy);
            w.WriteNumberValue(oz);
            w.WriteEndArray();
            w.WriteEndObject();
        }

        w.WriteEndArray();
        // SliceCore 模型模式不收窄到单盘。
        w.WriteNumber("restrictedPlate", -1);
        w.WriteNumber("schemaVersion", 1);
        w.WriteNumber("strideX", layout.StrideX);
        w.WriteNumber("strideY", layout.StrideY);
        if (layout.TruncatedFrom is int truncated)
        {
            w.WriteNumber("truncatedFrom", truncated);
        }

        w.WritePropertyName("unassigned");
        WriteMembers(w, s, unassigned);
        w.WriteEndObject();
    }

    private static void WriteMembers(Utf8JsonWriter w, DocumentState s, List<(int O, int I)> list)
    {
        w.WriteStartArray();
        foreach ((int o, int i) in list)
        {
            DocumentObject obj = s.Objects[o];
            w.WriteStartObject();
            w.WriteNumber("instanceId", obj.Instances[i].Id);
            w.WriteNumber("instanceIndex", i);
            w.WriteNumber("objectId", obj.Id);
            w.WriteNumber("objectIndex", o);
            w.WriteEndObject();
        }

        w.WriteEndArray();
    }

    private static void WriteConfig(Utf8JsonWriter w, string name, ImmutableSortedDictionary<string, string> config)
    {
        w.WriteStartObject(name);
        foreach (KeyValuePair<string, string> kv in config)
        {
            w.WriteString(kv.Key, kv.Value);
        }

        w.WriteEndObject();
    }

    internal static void WriteOffset(Utf8JsonWriter w, MeshOffset o, string name)
    {
        w.WriteStartArray(name);
        w.WriteNumberValue(o.X);
        w.WriteNumberValue(o.Y);
        w.WriteNumberValue(o.Z);
        w.WriteEndArray();
    }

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

    private static int ExtruderSetting(ImmutableSortedDictionary<string, string> config) =>
        config.TryGetValue("extruder", out string? text)
        && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            ? value
            : 0;
}
