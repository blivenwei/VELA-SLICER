using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text.Json;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>
/// 场景摘要 / 工程摘要的 <c>assembly</c> 段（场景摘要用 snake_case 键）：未派生时 null；否则 <c>{explosion_plan, objects:[{id, instances, name, volumes}]}</c>。
/// 零件的源为准备模型里同 GUID 的第一个模型零件（取网格用），找不到时 0；<c>source_guid</c> 是零件 GUID（分组爆炸的方案按它认成员）。
/// <c>explosion_plan</c> 是方案原文（一个 JSON 对象），没有时 null（D-UI-024 第 11 节）。
/// </summary>
public static class AssemblySummary
{
    public static void Write(Utf8JsonWriter w, DocumentState s, bool snake)
    {
        ArgumentNullException.ThrowIfNull(w);
        ArgumentNullException.ThrowIfNull(s);
        string K(string camel, string snakeName) => snake ? snakeName : camel;
        w.WritePropertyName("assembly");
        if (s.Assembly is not { } assembly)
        {
            w.WriteNullValue();
            return;
        }

        var sources = new Dictionary<string, (ulong Object, ulong Volume)>(StringComparer.Ordinal);
        foreach (DocumentObject o in s.Objects)
        {
            foreach (DocumentVolume v in o.Volumes)
            {
                if (v.Type == DocumentVolumeType.ModelPart && !string.IsNullOrEmpty(v.PartGuid))
                {
                    sources.TryAdd(v.PartGuid, (o.Id, v.Id));
                }
            }
        }

        w.WriteStartObject();
        w.WritePropertyName(K("explosionPlan", "explosion_plan"));
        if (ExplosionPlanEntry.Acceptable(s.ExplosionPlan))
        {
            w.WriteRawValue(s.ExplosionPlan!);
        }
        else
        {
            w.WriteNullValue();
        }

        w.WriteStartArray("objects");
        foreach (DocumentObject ao in assembly)
        {
            w.WriteStartObject();
            w.WriteNumber("id", ao.Id);
            w.WriteStartArray("instances");
            foreach (DocumentInstance i in ao.Instances)
            {
                w.WriteStartObject();
                Matrix(w, K("assembleTransform", "assemble_transform"), AssemblePose.Instance(i));
                w.WriteNumber("id", i.Id);
                w.WriteStartArray(K("offsetToAssembly", "offset_to_assembly"));
                w.WriteNumberValue(i.OffsetToAssembly.X);
                w.WriteNumberValue(i.OffsetToAssembly.Y);
                w.WriteNumberValue(i.OffsetToAssembly.Z);
                w.WriteEndArray();
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteString("name", ao.Name);
            w.WriteStartArray("volumes");
            foreach (DocumentVolume v in ao.Volumes)
            {
                (ulong so, ulong sv) = v.AssemblySource is { } g && sources.TryGetValue(g, out (ulong, ulong) src) ? src : (0UL, 0UL);
                w.WriteStartObject();
                Matrix(w, K("assembleTransform", "assemble_transform"), AssemblePose.Volume(v));
                w.WriteNumber("extruder", AssemblyEdit.ExtruderId(ao, v));
                w.WriteNumber("id", v.Id);
                w.WriteString("name", v.Name);
                w.WriteBoolean("printable", AssemblyEdit.Printable(s.Objects, v));
                w.WriteString(K("sourceGuid", "source_guid"), v.AssemblySource ?? string.Empty);
                w.WriteNumber(K("sourceObjectId", "source_object_id"), so);
                w.WriteNumber(K("sourceVolumeId", "source_volume_id"), sv);
                w.WriteNumber("type", (int)v.Type);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void Matrix(Utf8JsonWriter w, string name, Affine34 m)
    {
        w.WriteStartArray(name);
        foreach (double d in (ReadOnlySpan<double>)[m.A00, m.A01, m.A02, m.A03, m.A10, m.A11, m.A12, m.A13, m.A20, m.A21, m.A22, m.A23, 0, 0, 0, 1])
        {
            w.WriteNumberValue(d);
        }

        w.WriteEndArray();
    }
}
