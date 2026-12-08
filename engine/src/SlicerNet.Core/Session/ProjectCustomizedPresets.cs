using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Session;

/// <summary>
/// 打开工程时的"自定义预设"检查：照官方 Snapmaker Orca 2.4.1 <c>PresetBundle::validate_presets</c> 的前半段，列出工程里打印机与各耗材槽中"名字不是系统预设（含 <c>renamed_from
/// </c>）、<c>inherits_group</c> 对应项也不是系统预设（为空也算不是）"的预设名。工艺不查（官方同）。官方据此在打开前弹"Customized Preset"框，由应用弹。系统预设：预设库里各厂商的系统预设，耗材另加官方总会载入的
/// OrcaFilamentLibrary 的预设名（本引擎不带该库，名字表见 <c>assets/config/orca241_filament_library.json</c>），以及官方的缺省预设名。
/// </summary>
public static class ProjectCustomizedPresets
{
    private const string ResourceName = "SlicerNet.Core.Config.orca241_filament_library.json";

    private static readonly Lazy<(HashSet<string> Names, HashSet<string> Renamed)> OrcaLibrary = new(LoadOrcaLibrary);

    /// <summary>
    /// <paramref name="path"/> 的工程设置里不是系统预设的打印机、耗材预设名，按字节序、去重（官方 <c>std::set&lt;std::string&gt;</c>）。
    /// 没有工程设置、读不出时为空表（官方读不出工程设置时不走这一步）。
    /// </summary>
    public static IReadOnlyList<string> Find(string path, PresetLibrary library)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(library);
        byte[] bytes;
        try
        {
            if (!ProjectOpen.HasProjectSettings(path))
            {
                return [];
            }

            bytes = ProjectSave.ReadProjectSettings(path);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return [];
        }

        ConfigReadResult read = ConfigJsonFormat.Read(bytes, JsonDocumentKind.Project, ParseMode.Import, "project");
        return read.Document is null ? [] : Find(read.Document, library);
    }

    /// <summary>按已读入的工程设置 <paramref name="file"/> 检查（见 <see cref="Find(string, PresetLibrary)"/>）。</summary>
    public static IReadOnlyList<string> Find(ConfigDocument file, PresetLibrary library)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(library);
        var trees = new List<PresetTree>();
        foreach (VendorPresets v in ProjectOpen.Vendors(library))
        {
            trees.Add(v.Tree);
        }

        // 官方：inherits_group 补到 耗材数 + 2 项，打印机取第 耗材数 + 1 项；耗材名补到耗材数（filament_diameter 的项数）。
        int count = Elements(file, "filament_diameter").Count;
        List<string> inherits = Padded(Elements(file, "inherits_group"), count + 2);
        List<string> filaments = Padded(Elements(file, "filament_settings_id"), count);
        string printer = file.Get("printer_settings_id")?.Text ?? string.Empty;

        var found = new SortedSet<string>(StringComparer.Ordinal);
        if (!Valid(trees, PresetCategory.Machine, printer, inherits[count + 1]))
        {
            found.Add(printer);
        }

        for (int i = 0; i < count; i++)
        {
            if (!Valid(trees, PresetCategory.Filament, filaments[i], inherits[i + 1]))
            {
                found.Add(filaments[i]);
            }
        }

        return [.. found];
    }

    /// <summary>官方 <c>validate_preset</c>：名字是系统 / 缺省预设（名字或 renamed_from），否则 inherits 非空且恰是系统 / 缺省预设的名字。</summary>
    private static bool Valid(List<PresetTree> trees, PresetCategory category, string name, string inherits)
    {
        if (IsSystem(trees, category, name, allowRenamed: true))
        {
            return true;
        }

        return inherits.Length > 0 && IsSystem(trees, category, inherits, allowRenamed: false);
    }

    private static bool IsSystem(List<PresetTree> trees, PresetCategory category, string name, bool allowRenamed)
    {
        if (name.Length == 0)
        {
            return false;
        }

        if (name == (category == PresetCategory.Machine ? "Default Printer" : "Default Filament"))
        {
            return true;
        }

        foreach (PresetTree t in trees)
        {
            if (t.Find(category, name) is { } p && (allowRenamed || string.Equals(p.Name, name, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        if (category == PresetCategory.Filament)
        {
            (HashSet<string> names, HashSet<string> renamed) = OrcaLibrary.Value;
            return names.Contains(name) || (allowRenamed && renamed.Contains(name));
        }

        return false;
    }

    private static List<string> Padded(IReadOnlyList<string> values, int count)
    {
        var list = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            list.Add(i < values.Count ? values[i] : string.Empty);
        }

        return list;
    }

    private static IReadOnlyList<string> Elements(ConfigDocument d, string key) =>
        d.Get(key) is not { } v ? [] : v.Shape == ValueShape.Vector ? v.Elements : [v.Text];

    private static (HashSet<string>, HashSet<string>) LoadOrcaLibrary()
    {
        using Stream s = typeof(ProjectCustomizedPresets).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("embedded resource missing: " + ResourceName);
        using JsonDocument doc = JsonDocument.Parse(s);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var renamed = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement x in doc.RootElement.GetProperty("names").EnumerateArray())
        {
            names.Add(x.GetString()!);
        }

        foreach (JsonElement x in doc.RootElement.GetProperty("renamed_from").EnumerateArray())
        {
            renamed.Add(x.GetString()!);
        }

        return (names, renamed);
    }
}
