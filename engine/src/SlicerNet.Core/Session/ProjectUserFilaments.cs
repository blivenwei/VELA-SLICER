using System;
using System.Collections.Generic;
using System.IO;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Session;

/// <summary>
/// 工程打开时认的本机用户耗材预设：<c>project-open</c> 给的用户预设目录（第一次用到时按工程的厂商预设读一次，之后各盘的组合用同一份），
/// 或工程的用户预设快照（保存后重开自查，不读目录）。需按变体列对位的、与系统预设同名的、读不进的文件不算；目录列不出时当作没有用户预设。
/// </summary>
public sealed class ProjectUserFilaments
{
    private readonly string? directory;
    private readonly object gate = new();
    private IReadOnlyList<ResolvedPreset>? loaded;
    private string? loadedVendor;

    private ProjectUserFilaments(string? directory, IReadOnlyList<ResolvedPreset>? snapshot)
    {
        this.directory = directory;
        loaded = snapshot;
    }

    /// <summary>用户预设目录（绝对路径）。</summary>
    public static ProjectUserFilaments FromDirectory(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        return new ProjectUserFilaments(directory, null);
    }

    internal static ProjectUserFilaments FromSnapshot(IReadOnlyList<ResolvedPreset> snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new ProjectUserFilaments(null, snapshot);
    }

    /// <summary>按 <paramref name="vendor"/> 的系统预设解析出的用户耗材预设。</summary>
    internal IReadOnlyList<ResolvedPreset> Resolve(VendorPresets vendor)
    {
        ArgumentNullException.ThrowIfNull(vendor);
        lock (gate)
        {
            if (directory is null)
            {
                return loaded ?? [];
            }

            if (loaded is not null && string.Equals(loadedVendor, vendor.Vendor, StringComparison.Ordinal))
            {
                return loaded;
            }

            var filaments = new List<ResolvedPreset>();
            try
            {
                foreach (ResolvedPreset p in vendor.UserPresetOverlay(directory))
                {
                    if (p.Category == PresetCategory.Filament)
                    {
                        filaments.Add(p);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                filaments.Clear();
            }

            loaded = filaments;
            loadedVendor = vendor.Vendor;
            return loaded;
        }
    }
}
