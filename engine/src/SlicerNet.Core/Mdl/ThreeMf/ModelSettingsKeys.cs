using System;
using System.Collections.Frozen;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Mdl.ThreeMf;

/// <summary>
/// 逐物体 / 逐零件 metadata 键的分类。第 1 类结构键按完整键名逐字匹配；
/// 第 4 类为键表中归类含工艺的键与 <c>extruder</c>；第 2、3 类由 <see cref="Expander"/> 照原版处理，第 5 类照原版进配置层。
/// 〔Lix：<c>bbs_3mf.cpp</c>〕
/// </summary>
internal static class ModelSettingsKeys
{
    /// <summary>逐物体的结构键（第 1 类）。</summary>
    internal static FrozenSet<string> ObjectStructure { get; } = new[] { "name", "module" }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>逐零件的结构键（第 1 类）。</summary>
    internal static FrozenSet<string> PartStructure { get; } = new[]
    {
        "name", "matrix", "source_file", "source_object_id", "source_volume_id", "source_offset_x", "source_offset_y", "source_offset_z",
        "source_in_inches", "source_in_meters", "merged_group_id", "mesh_shared",
        "uuid", "assembly_src_guid", // 零件 GUID 与装配源 GUID〔Bambu Studio bbs_3mf.cpp〕
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>第 4 类：普通设置覆盖键（键表中归类含工艺的键，以及 <c>extruder</c>）。</summary>
    internal static bool IsOverride(string key) =>
        key == "extruder" || KeyRegistry.Find(key) is { } def && def.Category.HasFlag(KeyCategory.Process);

    /// <summary>该键不进配置层（第 1 类结构键）。</summary>
    internal static bool IsStructure(string key, bool part) => (part ? PartStructure : ObjectStructure).Contains(key);
}
