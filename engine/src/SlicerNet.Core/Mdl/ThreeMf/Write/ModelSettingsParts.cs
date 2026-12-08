using System;
using System.Collections.Generic;
using System.Text;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Mdl.Zip;
using SlicerNet.Core.Session;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>model_settings 的扩展段：在对象、部件、盘三段里追加元数据，或在盘之后追加整段 XML（如 assemble）。键值由写出器转义；<see cref="WriteTrailing"/> 写的是原样 XML，需自行用 <see
/// cref="XmlText.Escape"/>。</summary>
public abstract class ModelSettingsSection
{
    public virtual IEnumerable<KeyValuePair<string, string>> ObjectMetadata(PackageWriteContext context, int objectIndex) => [];

    /// <summary>部件的追加元数据（写在部件配置键之后、mesh_stat 之前）。</summary>
    public virtual IEnumerable<KeyValuePair<string, string>> PartMetadata(PackageWriteContext context, int objectIndex, int volumeIndex) => [];

    public virtual IEnumerable<KeyValuePair<string, string>> PlateMetadata(PackageWriteContext context, int plateIndex) => [];

    /// <summary>盘之后、<c>&lt;/config&gt;</c> 之前的整段 XML。</summary>
    public virtual void WriteTrailing(PackageWriteContext context, StringBuilder xml)
    {
    }
}

/// <summary>对象段透传的元数据（D-DCL-001 5.3）：<see cref="DocumentObject.OpaqueMetadata"/> 按原值写回（Neotko 贴花与对称涂色键）。</summary>
internal sealed class OpaqueObjectMetadata : ModelSettingsSection
{
    public static OpaqueObjectMetadata Instance { get; } = new();

    public override IEnumerable<KeyValuePair<string, string>> ObjectMetadata(PackageWriteContext context, int objectIndex) =>
        context.State.Objects[objectIndex].OpaqueMetadata;
}

/// <summary>
/// <c>Metadata/model_settings.config</c> 策略：对象段（名字、对象配置）、部件段（类型、名字、矩阵、部件配置、网格统计）、
/// 盘段（plater_id、名字、锁定、盘配置、实例成员），形如原版〔Lix bbs_3mf.cpp〕。其余段由 <see cref="ModelSettingsSection"/> 补。
/// </summary>
public sealed class ModelSettingsParts : IPartPolicy
{
    public const string EntryName = "Metadata/model_settings.config";

    private static readonly Dictionary<string, string> PlateKeyNames = new(StringComparer.Ordinal)
    {
        ["curr_bed_type"] = "bed_type",
        ["filament_map"] = "filament_maps",
        ["filament_volume_map"] = "filament_volume_maps",
    };

    private readonly List<ModelSettingsSection> sections = [];

    public ModelSettingsParts(params ModelSettingsSection[] sections)
    {
        ArgumentNullException.ThrowIfNull(sections);
        this.sections.Add(OpaqueObjectMetadata.Instance); // 每个写出入口都透传
        this.sections.AddRange(sections);
    }

    public string Name => "model-settings";

    public ModelSettingsParts AddSection(ModelSettingsSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        sections.Add(section);
        return this;
    }

    public bool Claims(string entryName) => PartNames.FoldAscii(entryName) == PartNames.FoldAscii(EntryName);

    public void Write(PackageWriteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        DocumentState state = context.State;
        ObjectNumbering ids = context.Numbering;
        var sb = new StringBuilder(4096);
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<config>\n");
        for (int i = 0; i < state.Objects.Length; i++)
        {
            DocumentObject o = state.Objects[i];
            sb.Append("  <object id=\"").Append(XmlText.Number(ids.ObjectIds[i])).Append("\">\n");
            if (o.Name.Length > 0)
            {
                Meta(sb, "    ", "name", o.Name);
            }

            foreach (KeyValuePair<string, string> kv in o.Config)
            {
                Meta(sb, "    ", kv.Key, kv.Value);
            }

            foreach (ModelSettingsSection s in sections)
            {
                foreach (KeyValuePair<string, string> kv in s.ObjectMetadata(context, i))
                {
                    Meta(sb, "    ", kv.Key, kv.Value);
                }
            }

            for (int k = 0; k < o.Volumes.Length; k++)
            {
                WritePart(sb, context, o.Volumes[k], ids.VolumeIds[i][k], i, k);
            }

            sb.Append("  </object>\n");
        }

        IReadOnlyList<IReadOnlyList<PlateMember>> members = context.PlateMembers;
        for (int p = 0; p < members.Count; p++)
        {
            DocumentPlate? plate = p < state.Plates.Length ? state.Plates[p] : null;
            sb.Append("  <plate>\n");
            Meta(sb, "    ", "plater_id", XmlText.Number(p + 1));
            Meta(sb, "    ", "plater_name", plate?.Name ?? string.Empty);
            Meta(sb, "    ", "locked", plate is { Locked: true } ? "true" : "false");
            if (plate is not null)
            {
                foreach (KeyValuePair<string, string> kv in plate.Config)
                {
                    Meta(sb, "    ", PlateKeyNames.TryGetValue(kv.Key, out string? mk) ? mk : kv.Key, PlateValue(kv.Key, kv.Value));
                }
            }

            foreach (ModelSettingsSection s in sections)
            {
                foreach (KeyValuePair<string, string> kv in s.PlateMetadata(context, p))
                {
                    Meta(sb, "    ", kv.Key, kv.Value);
                }
            }

            foreach (PlateMember m in members[p])
            {
                sb.Append("    <model_instance>\n");
                Meta(sb, "      ", "object_id", XmlText.Number(ids.ObjectIds[m.ObjectIndex]));
                Meta(sb, "      ", "instance_id", XmlText.Number(m.InstanceIndex));
                // 原版 identify_id 为实例的运行期 ID；这里用会话实例 ID（同样在文档内唯一）。
                Meta(sb, "      ", "identify_id", XmlText.Number(state.Objects[m.ObjectIndex].Instances[m.InstanceIndex].Id));
                sb.Append("    </model_instance>\n");
            }

            sb.Append("  </plate>\n");
        }

        WriteAssemble(sb, state, ids);

        foreach (ModelSettingsSection s in sections)
        {
            s.WriteTrailing(context, sb);
        }

        sb.Append("</config>\n");
        context.AddEntry(EntryName, Encoding.UTF8.GetBytes(sb.ToString()));
    }

    /// <summary>一个部件：精确接缝辅助体按 modifier_part 存、真类型记在 precise_seam_type，配置键加 precise_seam_config: 前缀〔Lix bbs_3mf.cpp〕；矩阵为 4×4 行优先。</summary>
    private void WritePart(StringBuilder sb, PackageWriteContext context, DocumentVolume v, int id, int objectIndex, int volumeIndex)
    {
        bool seam = v.Type is >= DocumentVolumeType.PreciseSeamCenter and <= DocumentVolumeType.PreciseSeamNeutral;
        sb.Append("    <part id=\"").Append(XmlText.Number(id)).Append("\" subtype=\"").Append(seam ? "modifier_part" : TypeName(v.Type)).Append('"');
        if (!string.IsNullOrEmpty(v.PartGuid))
        {
            sb.Append(" uuid=\"").Append(XmlText.Escape(v.PartGuid)).Append('"');
        }

        sb.Append(">\n");
        if (seam)
        {
            Meta(sb, "      ", "precise_seam_type", TypeName(v.Type));
        }

        if (v.Name.Length > 0)
        {
            Meta(sb, "      ", "name", v.Name);
        }

        Meta(sb, "      ", "matrix", Matrix44(v.Transform));
        WriteSource(sb, v);

        foreach (KeyValuePair<string, string> kv in v.Config)
        {
            Meta(sb, "      ", seam ? "precise_seam_config:" + kv.Key : kv.Key, kv.Value);
        }

        foreach (ModelSettingsSection s in sections)
        {
            foreach (KeyValuePair<string, string> kv in s.PartMetadata(context, objectIndex, volumeIndex))
            {
                Meta(sb, "      ", kv.Key, kv.Value);
            }
        }

        // 透传的浮雕元素原文：每个元素一行、缩进三格（同原版 bbs_3mf.cpp），在全部 metadata 之后、mesh_stat 之前。
        if (v.Emboss is { } emboss)
        {
            foreach (string element in emboss.Elements)
            {
                sb.Append("   ").Append(element).Append('\n');
            }
        }

        sb.Append("      <mesh_stat edges_fixed=\"0\" degenerate_facets=\"0\" facets_removed=\"0\" facets_reversed=\"0\" backwards_edges=\"0\"/>\n");
        sb.Append("    </part>\n");
    }

    /// <summary>
    /// 部件的来源记录〔2.4.1 bbs_3mf.cpp〕：来源未清空且 <c>source_file</c> 非空时写
    /// <c>source_file</c>（全路径）、<c>source_object_id</c>、<c>source_volume_id</c>、<c>source_offset_x/y/z</c>（没有源偏移时写 0）；没有
    /// <c>source_file</c> 而源偏移已知时只写源偏移。
    /// 英寸换算写 <c>source_in_inches</c> = 1、米换算写 <c>source_in_meters</c> = 1，两个各写各的（原版英寸优先只写一个，两个都为真时重开丢米标记）。清空的来源不写 <c>source_file</c>、序号与源偏移，换算标记照写。
    /// </summary>
    private static void WriteSource(StringBuilder sb, DocumentVolume v)
    {
        MeshOffset? offset = v.SourceCleared ? null : v.SourceOffset;
        if (!v.SourceCleared && !string.IsNullOrEmpty(v.SourceFile))
        {
            Meta(sb, "      ", "source_file", v.SourceFile);
            Meta(sb, "      ", "source_object_id", XmlText.Number(v.SourceObjectIndex));
            Meta(sb, "      ", "source_volume_id", XmlText.Number(v.SourceVolumeIndex));
            offset ??= default(MeshOffset);
        }

        if (offset is { } o)
        {
            Meta(sb, "      ", "source_offset_x", XmlText.Number(o.X));
            Meta(sb, "      ", "source_offset_y", XmlText.Number(o.Y));
            Meta(sb, "      ", "source_offset_z", XmlText.Number(o.Z));
        }

        if (v.SourceInInches)
        {
            Meta(sb, "      ", "source_in_inches", "1");
        }

        if (v.SourceInMeters)
        {
            Meta(sb, "      ", "source_in_meters", "1");
        }
    }

    private static void Meta(StringBuilder sb, string indent, string key, string value) =>
        sb.Append(indent).Append("<metadata key=\"").Append(XmlText.Escape(key)).Append("\" value=\"").Append(XmlText.Escape(value)).Append("\"/>\n");

    internal static string TypeName(DocumentVolumeType t) => t switch
    {
        DocumentVolumeType.NegativeVolume => "negative_part",
        DocumentVolumeType.ParameterModifier => "modifier_part",
        DocumentVolumeType.SupportBlocker => "support_blocker",
        DocumentVolumeType.SupportEnforcer => "support_enforcer",
        DocumentVolumeType.PreciseSeamCenter => "precise_seam_center",
        DocumentVolumeType.PreciseSeamLeft => "precise_seam_left",
        DocumentVolumeType.PreciseSeamRight => "precise_seam_right",
        DocumentVolumeType.PreciseSeamEnforced => "precise_seam_enforced",
        DocumentVolumeType.PreciseSeamBlocked => "precise_seam_blocked",
        DocumentVolumeType.PreciseSeamNeutral => "precise_seam_neutral",
        _ => "normal_part",
    };

    /// <summary>
    /// 装配视图的位置，照 Bambu：盘之后一段 <c>&lt;assemble&gt;</c>；已记录的实例写 object_id、instance_id、transform、offset，
    /// 已记录装配矩阵的零件再写 object_id、volume_id、transform；transform 按 ST_Matrix3D（逐列 m(0,c) m(1,c) m(2,c)）〔Bambu Studio bbs_3mf.cpp〕。
    /// 实例的矩阵按装配视图里的（缩放随打印变换，原版写 get_assemble_transformation）。
    /// </summary>
    private static void WriteAssemble(StringBuilder sb, DocumentState state, ObjectNumbering ids)
    {
        sb.Append("  <assemble>\n");
        for (int o = 0; o < state.Objects.Length; o++)
        {
            DocumentObject obj = state.Objects[o];
            string objectId = XmlText.Number(ids.ObjectIds[o]);
            for (int i = 0; i < obj.Instances.Length; i++)
            {
                DocumentInstance inst = obj.Instances[i];
                if (!inst.AssembleInitialized)
                {
                    continue;
                }

                sb.Append("   <assemble_item object_id=\"").Append(objectId).Append("\" instance_id=\"").Append(XmlText.Number(i))
                    .Append("\" transform=\"").Append(Matrix3mf(AssemblePose.Instance(inst))).Append("\" offset=\"")
                    .Append(XmlText.Number(inst.OffsetToAssembly.X)).Append(' ').Append(XmlText.Number(inst.OffsetToAssembly.Y)).Append(' ')
                    .Append(XmlText.Number(inst.OffsetToAssembly.Z)).Append("\" />\n");
            }

            for (int v = 0; v < obj.Volumes.Length; v++)
            {
                if (obj.Volumes[v].Assemble is not { } m)
                {
                    continue;
                }

                sb.Append("   <assemble_item object_id=\"").Append(objectId).Append("\" volume_id=\"").Append(XmlText.Number(v))
                    .Append("\" transform=\"").Append(Matrix3mf(m)).Append("\" />\n");
            }
        }

        sb.Append("  </assemble>\n");
    }

    // ST_Matrix3D 次序：逐列写 3 行（m(0,c) m(1,c) m(2,c)，c = 0..3）。
    private static string Matrix3mf(Affine34 a) => string.Join(' ',
        XmlText.Number(a.A00), XmlText.Number(a.A10), XmlText.Number(a.A20),
        XmlText.Number(a.A01), XmlText.Number(a.A11), XmlText.Number(a.A21),
        XmlText.Number(a.A02), XmlText.Number(a.A12), XmlText.Number(a.A22),
        XmlText.Number(a.A03), XmlText.Number(a.A13), XmlText.Number(a.A23));

    private static string Matrix44(Affine34 a) => string.Join(' ',
        XmlText.Number(a.A00), XmlText.Number(a.A01), XmlText.Number(a.A02), XmlText.Number(a.A03),
        XmlText.Number(a.A10), XmlText.Number(a.A11), XmlText.Number(a.A12), XmlText.Number(a.A13),
        XmlText.Number(a.A20), XmlText.Number(a.A21), XmlText.Number(a.A22), XmlText.Number(a.A23),
        "0", "0", "0", "1");

    /// <summary>盘配置值写成原版盘元数据的文本：布尔为 true / false，整数向量以空格分隔〔Lix bbs_3mf.cpp〕。其余照存的原版序列化文本。</summary>
    private static string PlateValue(string key, string value)
    {
        if (!NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec))
        {
            return value;
        }

        if (spec.Kind == NativeKind.Bool)
        {
            return value is "1" or "true" ? "true" : "false";
        }

        if (spec.Kind == NativeKind.Ints && NativeOptionCodec.TryGetItems(key, value, out string[] items))
        {
            return string.Join(' ', items);
        }

        return value;
    }
}
