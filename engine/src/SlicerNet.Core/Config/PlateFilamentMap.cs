using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>One reason from <see cref="PlateFilamentMap.Judge"/>: support code, key, value text as written, explanation.</summary>
public sealed record PlateFilamentMapReason(string Code, string Key, string Value, string Detail);

/// <summary>原先的盘级映射判定。现照原版逐层叠加：盘级层带盘的缺省模式 Auto For Flush（盘上写了才覆盖），盘级 Manual 而无 filament_maps 时取工程级映射〔Lix：PartPlate.cpp〕；本类只留常量与空判定给既有测试。</summary>
public static class PlateFilamentMap
{
    public const string AutoCode = "FILAMENT_MAP_AUTO";

    /// <summary>撤销：盘级映射照原版读入与回退，不再判"盘级映射无效"；常量只留给既有测试。</summary>
    public const string InvalidCode = "PLATE_FILAMENT_MAP_INVALID";

    /// <summary>撤销：原先判所选盘的映射，现均照原版逐层叠加，不再有盘级专有的判定；恒返回 null，只留给既有测试。</summary>
    public static PlateFilamentMapReason? Judge(IReadOnlyList<KeyValuePair<string, string>>? plateMetadata, int filamentCount, int headCount, bool projectMapIsIdentity = false)
    {
        // 盘未设模式时照原版取盘的缺省模式 Auto For Flush〔Lix：PartPlate.cpp〕，生效模式由 P2 的 FILAMENT_MAP_AUTO 行判。方法只留给既有测试。
        return null;
    }
}
