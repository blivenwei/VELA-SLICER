using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Session;

/// <summary>
/// 模型模式的工程保存（<c>model-project-save</c>）的配置与校验部分：
/// <list type="number">
/// <item>所选预设按原版的宽形式组合（<see cref="PresetCombiner.CombineProject"/>，即 <c>full_config_secure</c>），叠上选择时的工程层；</item>
/// <item>会话相对选择基础层改过的键（选择时的打印机、工艺覆盖值也算）按原版的列规则存进宽形式，并记入 <c>different_settings_to_system</c>（0 = 工艺，1..n = 耗材，n+1 = 打印机）；</item>
/// <item>去掉校准键、打 <c>project_schema_version</c>，按 <c>save_to_json</c> 的形式写出。</item>
/// </list>
/// 工艺变体键照原版存：所选工艺为窄形式，只带共享改动；用户在个别头上设的值存进宽布局（<c>print_extruder_override</c> 标记、<c>print_extruder_value_nozzle</c>
/// 尺寸戳）。派生头的组合值不存，重开时再从其尺寸的预设组合（不照 RC2 冻结派生值，好于原版）。
/// </summary>
public static partial class ProjectSave
{
    /// <summary>原版写工程时不属于工程的键与写出器自己的记录。</summary>
    private static readonly string[] IgnoredKeys = ["different_settings_to_system", "print_extruder_override", "print_extruder_value_nozzle", "u1tco_machine_calibration"];

    /// <summary>槽颜色与由它们导出的冲刷量：工程键，原样存，不进预设列。</summary>
    private static readonly string[] ProjectColourKeys = ["filament_colour", "filament_multi_colors", "filament_colour_mode", "filament_colour_type", "filament_multi_colour", "flush_volumes_matrix"];

    /// <summary><c>full_config_secure</c> 去掉的打印主机键。</summary>
    private static readonly string[] PrintHostKeys = ["print_host", "print_host_webui", "printhost_apikey", "printhost_cafile", "printhost_user", "printhost_password", "printhost_port"];

    private const string DifferentSettings = "different_settings_to_system";

    /// <summary>
    /// 最后改名失败时原版的回复：原版存到暂存文件后由应用 <c>File.Move(stage, target, overwrite)</c> 换上，回其 .NET 异常的英文原文
    /// （"The file '…' already exists." 等，本程序以 UseSystemResourceKeys 发布，按 <see cref="OmshWriter.DotNetIoMessage"/> 写出）。
    /// </summary>
    public static string MoveFailureMessage(Exception failure, string target) => OmshWriter.DotNetIoMessage(failure, Path.GetFullPath(target));
    private const string CalibrationKey = "u1tco_machine_calibration";

    /// <summary>按头设值时加读写的记账键：加载器把记录里没列的工艺键重置成父预设的值。</summary>
    private static readonly string[] PerHeadBookkeeping = ["print_extruder_id", "print_extruder_override", "print_extruder_value_nozzle", "print_extruder_variant"];

    /// <summary>不能按头设的工艺变体键。</summary>
    private static readonly string[] UniformKeys = ["enable_overhang_speed", "slowdown_for_curled_perimeters", "small_perimeter_threshold"];

    /// <summary>原版 <c>full_config_secure()</c> 的宽形式：各预设的变体列不展开，耗材按各自变体数拼接，用户工艺的身份照写；不含工程层。工程保存与 <c>patch_saved_config</c>
    /// 用它。会话没有预设来源或耗材值读不成时为 null。</summary>
    internal static Dictionary<string, ConfigValue>? FullConfigSecure(DocumentState state, out string? errorCode, out string? message)
    {
        errorCode = null;
        message = null;
        if (state.Presets is not { Sources: not null } presets)
        {
            errorCode = "Unsupported";
            message = "Select printer, process and filament presets before saving a project";
            return null;
        }

        var diagnostics = new ConfigDiagnostics();
        PresetSelectionSources src = presets.Sources!;

        // 读工程时组合的会话：各槽在编耗材（系统预设 + 工程里改过的键，含未选中的变体列）作宽形式的耗材基础（照 Lix full_config_secure 取在编预设）。
        List<IReadOnlyDictionary<string, ConfigValue>?>? filamentOverrides = null;
        if (src.Request.FilamentOverrides is { } fos)
        {
            filamentOverrides = [];
            for (int i = 0; i < src.Filaments.Count; i++)
            {
                if (i >= fos.Count || fos[i] is not { } fo)
                {
                    filamentOverrides.Add(null);
                    continue;
                }

                if (PresetSelection.Overrides(fo, PresetCombiner.Loaded(src.Filaments[i], PresetCombiner.Filament, diagnostics, withSafetyKeys: true), out string? bad) is not { } parsed)
                {
                    errorCode = "Unsupported";
                    message = "Project filament values cannot be stored again: " + bad;
                    return null;
                }

                filamentOverrides.Add(parsed);
            }
        }

        Dictionary<string, ConfigValue> saved = PresetCombiner.CombineProject(src.Printer, src.Process, src.Filaments, diagnostics, filamentOverrides);

        // 读工程时组合的会话：在编打印机（系统预设 + 工程里改过的打印机键，宽形式、含没被读的变体列）；只取系统预设会让没被读的列丢成系统值。
        if (src.Request.PrinterOverrides is { Count: > 0 } po)
        {
            if (PresetSelection.Overrides(po, PresetCombiner.Loaded(src.Printer, PresetCombiner.Printer, diagnostics, withSafetyKeys: true), out string? bad) is not { } parsed)
            {
                errorCode = "Unsupported";
                message = "Project printer values cannot be stored again: " + bad;
                return null;
            }

            // 与系统值不同的键记入差异记录的打印机项（末项）：原版按在编预设与父预设的差异记，重开时只取记录里的打印机键，其余重置为父预设值。
            var printerKeys = new HashSet<string>(LixDefaults.KeysOfPresetType(PresetCombiner.Printer), StringComparer.Ordinal);
            var changed = new SortedSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, ConfigValue> kv in parsed)
            {
                if (saved.TryGetValue(kv.Key, out ConfigValue? system))
                {
                    if (!system.Equals(kv.Value) && printerKeys.Contains(kv.Key) && Array.IndexOf(IgnoredKeys, kv.Key) < 0)
                    {
                        changed.Add(kv.Key);
                    }

                    saved[kv.Key] = kv.Value;
                }
            }

            if (changed.Count > 0)
            {
                int n = src.Filaments.Count + 2;
                List<string> entries = saved.TryGetValue(DifferentSettings, out ConfigValue? ds) && ds.Shape == ValueShape.Vector && ds.Elements.Count == n
                    ? [.. ds.Elements] : [.. Repeat(string.Empty, n)];
                foreach (string key in changed)
                {
                    entries[^1] = MarkDifferent(entries[^1], key);
                }

                saved[DifferentSettings] = ConfigValue.Vector(entries);
            }
        }

        if (src.UserProcess is { } user)
        {
            PresetSelection.UserProcessIdentity(saved, user, src.Filaments.Count);
        }
        else if (ProjectProcessName(src) is { } names)
        {
            ProjectProcessIdentity(saved, names, src.Filaments.Count);
        }

        if (ProjectPrinterName(src) is { } printerNames)
        {
            ProjectPrinterIdentity(saved, printerNames, src.Filaments.Count);
        }

        UserFilamentDifferences(saved, src.Filaments, filamentOverrides, diagnostics);
        return saved;
    }

    /// <summary>
    /// 读工程时选中的工艺不是组合用的系统预设（工程里改名的用户工艺另建的外部预设"原名(文件名)"，或工程内嵌的工艺预设）时的名字与继承；否则 null。
    /// 选过别的工艺后（<see cref="PresetSelectionRequest.ProjectNames"/> 的工艺项已清空或父预设不同）为 null。
    /// </summary>
    private static ProjectPresetNames? ProjectProcessName(PresetSelectionSources src) =>
        src.UserProcess is null && src.Request.ProjectNames is { } pn && pn.Process.Length > 0 && pn.ProcessParent == src.Process.Name && pn.Process != src.Process.Name
            ? pn : null;

    /// <summary>
    /// 选中的工艺名照写（原版 <c>print_settings_id = prints.get_selected_preset_name()</c>）：会话里的工艺是读工程时另建的外部预设（或内嵌预设）时写它的名字，
    /// <c>inherits_group</c> 首项写会话的继承（外部预设以所用的内置基础为继承）。写组合基础的系统名会让重开得到系统名、与会话不同，保存的重开核对因此拒存。
    /// </summary>
    private static void ProjectProcessIdentity(Dictionary<string, ConfigValue> saved, ProjectPresetNames names, int filaments)
    {
        saved["print_settings_id"] = ConfigValue.Scalar(names.Process);
        SetInherits(saved, 0, names.ProcessInherits, filaments);
    }

    /// <summary>读工程时选中的打印机不是组合用的系统预设（工程里改名的用户打印机另建的外部预设"原名(文件名)"，或工程内嵌的打印机预设）时的名字与继承；否则 null。换过打印机后（父预设不同）为 null。</summary>
    private static ProjectPresetNames? ProjectPrinterName(PresetSelectionSources src) =>
        src.Request.ProjectNames is { } pn && pn.Printer.Length > 0 && pn.PrinterParent == src.Printer.Name && pn.Printer != src.Printer.Name ? pn : null;

    /// <summary>选中的打印机名照写（原版 <c>printer_settings_id = printers.get_selected_preset_name()</c>），<c>inherits_group</c>
    /// 末项写会话的继承（与工艺同理，否则重开核对报 printer_settings_id 不一致）。</summary>
    private static void ProjectPrinterIdentity(Dictionary<string, ConfigValue> saved, ProjectPresetNames names, int filaments)
    {
        saved["printer_settings_id"] = ConfigValue.Scalar(names.Printer);
        SetInherits(saved, filaments + 1, names.PrinterInherits, filaments);
    }

    /// <summary><c>inherits_group</c>（工艺、各槽耗材、打印机，共 N + 2 项）第 <paramref name="index"/> 项；全空时去掉该键。</summary>
    private static void SetInherits(Dictionary<string, ConfigValue> saved, int index, string value, int filaments)
    {
        List<string> inherits = saved.TryGetValue("inherits_group", out ConfigValue? ig) && ig.Shape == ValueShape.Vector && ig.Elements.Count == filaments + 2
            ? [.. ig.Elements] : [.. Repeat(string.Empty, filaments + 2)];
        inherits[index] = value;
        if (inherits.Exists(x => x.Length > 0))
        {
            saved["inherits_group"] = ConfigValue.Vector(inherits);
        }
        else
        {
            saved.Remove("inherits_group");
        }
    }

    /// <summary>
    /// 工程内嵌的工艺预设（<c>Metadata/process_settings_N.config</c>）：所写工程配置的工艺名是读工程时另建的外部预设（或内嵌预设）时，照原版把它作为工程内嵌预设写出，重开时凭它认出这个名字，不再退回系统名或另起"名字(新文件名)"。
    /// 值取所写工程配置的工艺键。<paramref name="sourceEntries"/> / <paramref name="sourcePresets"/>
    /// 为照拷的源包条目名与其中的内嵌预设（工程模式照拷；模型模式为空）：已有同名工艺预设时不写，序号取其中没用的。不需要时为 null。
    /// </summary>
    internal static (string Entry, byte[] Bytes)? EmbeddedProcess(DocumentState state, byte[]? settings, string version, IReadOnlyCollection<string> sourceEntries,
        IReadOnlyList<ProjectEmbeddedPreset> sourcePresets)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.Presets?.Sources is { } src && ProjectProcessName(src) is { } names
            ? Embedded(ProjectArchiveFacts.TypePrint, PresetCombiner.Print, "print_settings_id", "Metadata/process_settings_", names.Process, names.ProcessInherits,
                settings, version, sourceEntries, sourcePresets)
            : null;
    }

    /// <summary>
    /// 工程内嵌的打印机预设（<c>Metadata/machine_settings_N.config</c>），与 <see cref="EmbeddedProcess"/> 同理：所写工程配置的打印机名是读工程时另建的外部预设
    /// （或内嵌预设）时照原版写出，重开时凭它认出这个名字。不需要时为 null。
    /// </summary>
    internal static (string Entry, byte[] Bytes)? EmbeddedPrinter(DocumentState state, byte[]? settings, string version, IReadOnlyCollection<string> sourceEntries,
        IReadOnlyList<ProjectEmbeddedPreset> sourcePresets)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.Presets?.Sources is { } src && ProjectPrinterName(src) is { } names
            ? Embedded(ProjectArchiveFacts.TypePrinter, PresetCombiner.Printer, "printer_settings_id", "Metadata/machine_settings_", names.Printer, names.PrinterInherits,
                settings, version, sourceEntries, sourcePresets)
            : null;
    }

    private static (string Entry, byte[] Bytes)? Embedded(int type, string presetType, string idKey, string prefix, string name, string inherits, byte[]? settings,
        string version, IReadOnlyCollection<string> sourceEntries, IReadOnlyList<ProjectEmbeddedPreset> sourcePresets)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(sourceEntries);
        ArgumentNullException.ThrowIfNull(sourcePresets);
        if (settings is null)
        {
            return null;
        }

        ConfigReadResult read = ConfigJsonFormat.Read(settings, JsonDocumentKind.Project, ParseMode.Import, "project");
        if (read.Document is not { } written || written.Get(idKey)?.Text != name)
        {
            return null;   // 工程配置照拷源包（没有改动）时名字是源包的，不另写
        }

        foreach (ProjectEmbeddedPreset p in sourcePresets)
        {
            if (p.Type == type && p.Name == name)
            {
                return null;
            }
        }

        var preset = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
        foreach (string key in LixDefaults.KeysOfPresetType(presetType))
        {
            if (written.Get(key) is { } v)
            {
                preset[key] = v;
            }
        }

        preset[idKey] = ConfigValue.Scalar(name);
        preset["inherits"] = ConfigValue.Scalar(inherits);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string e in sourceEntries)
        {
            used.Add(e.Replace('\\', '/'));
        }

        for (int k = 1; ; k++)
        {
            string entry = prefix + k.ToString(CultureInfo.InvariantCulture) + ".config";
            if (!used.Contains(entry))
            {
                return (entry, Json(preset, version, name));
            }
        }
    }

    /// <summary>用户耗材预设槽的差异记录项（<see cref="PresetSelection.UserFilamentDifferences"/>）写进 <c>different_settings_to_system</c>（N + 2
    /// 项，没有时先建全空的）；没有用户耗材槽时不动（系统预设的工程照旧逐字节相同）。</summary>
    private static void UserFilamentDifferences(Dictionary<string, ConfigValue> saved, IReadOnlyList<ResolvedPreset> filaments,
        List<IReadOnlyDictionary<string, ConfigValue>?>? filamentOverrides, ConfigDiagnostics diagnostics)
    {
        if (!filaments.Any(f => f.UserOrigin is not null))
        {
            return;
        }

        int n = filaments.Count;
        var entries = saved.TryGetValue(DifferentSettings, out ConfigValue? ds) && ds.Shape == ValueShape.Vector && ds.Elements.Count == n + 2
            ? new List<string>(ds.Elements) : [.. Repeat(string.Empty, n + 2)];
        for (int i = 0; i < n; i++)
        {
            IReadOnlyDictionary<string, ConfigValue>? fo = filamentOverrides is not null && i < filamentOverrides.Count ? filamentOverrides[i] : null;
            if (PresetSelection.UserFilamentDifferences(filaments[i], fo, diagnostics) is { } keys)
            {
                entries[i + 1] = keys;
            }
        }

        saved[DifferentSettings] = ConfigValue.Vector(entries);
    }

    /// <summary><c>Metadata/project_settings.config</c> 的字节。失败时返回 null，<paramref name="errorCode"/> / <paramref name="message"/>
    /// 为应答。<paramref name="version"/> 为文件头的版本号。</summary>
    public static byte[]? ProjectSettings(DocumentState state, VendorPresets vendor, string version, out string? errorCode, out string? message)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(vendor);
        ArgumentNullException.ThrowIfNull(version);
        errorCode = null;
        message = null;
        if (state.Presets is not { Sources: { } src } presets)
        {
            errorCode = "Unsupported";
            message = "Select printer, process and filament presets before saving a project";
            return null;
        }

        if (FullConfigSecure(state, out errorCode, out message) is not { } saved)
        {
            return null;
        }

        // 工程层：选择时的工程键（原版 bundle.project_config）。
        Dictionary<string, string> baseLayer = Map(presets.BaseLayer);
        foreach (string key in LixDefaults.ProjectOptionKeys)
        {
            if (baseLayer.TryGetValue(key, out string? text) && PresetSelection.Parse(key, text) is { } v)
            {
                saved[key] = v;
            }
        }

        foreach (string key in PrintHostKeys)
        {
            saved.Remove(key);
        }

        // 会话的有效配置；单色显示项随 filament_colour。
        Dictionary<string, string> effective = Map(state.Config);
        effective.Remove(CalibrationKey);
        if (Items(effective, "filament_multi_colors") is { } multi && Items(effective, "filament_colour") is { } colours && multi.Length == colours.Length)
        {
            bool changed = false;
            for (int i = 0; i < colours.Length; i++)
            {
                if (!multi[i].Contains(' ', StringComparison.Ordinal) && multi[i] != colours[i])
                {
                    multi[i] = colours[i];
                    changed = true;
                }
            }

            if (changed)
            {
                effective["filament_multi_colors"] = ConfigTextCodec.EncodeStringVector(multi);
            }
        }

        // 改动：与选择基础层不同的键，加上选择时的打印机、工艺覆盖键（原版写进在编预设，记为与系统预设不同）。
        var edits = new SortedSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in effective)
        {
            if (Array.IndexOf(IgnoredKeys, kv.Key) < 0 && (!baseLayer.TryGetValue(kv.Key, out string? b) || b != kv.Value))
            {
                edits.Add(kv.Key);
            }
        }

        foreach (IReadOnlyDictionary<string, string>? overrides in (IReadOnlyDictionary<string, string>?[])[src.Request.PrinterOverrides, src.Request.ProcessOverrides])
        {
            foreach (string key in overrides?.Keys ?? [])
            {
                if (effective.ContainsKey(key) && Array.IndexOf(IgnoredKeys, key) < 0)
                {
                    edits.Add(key);
                }
            }
        }

        // 读工程时组合的会话：工程里改过的耗材键同样写进在编耗材。
        foreach (IReadOnlyDictionary<string, string>? overrides in src.Request.FilamentOverrides ?? [])
        {
            foreach (string key in overrides?.Keys ?? [])
            {
                if (effective.ContainsKey(key) && Array.IndexOf(IgnoredKeys, key) < 0)
                {
                    edits.Add(key);
                }
            }
        }

        // 会话里已标记的头值键（读工程后的会话：文件里用户按头设的值）同样是改动，再存时仍按头存（照 Lix full_config_secure 存 print_extruder_override）。
        foreach (string entry in Items(effective, "print_extruder_override") ?? [])
        {
            foreach (string key in entry.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (effective.ContainsKey(key) && Array.IndexOf(IgnoredKeys, key) < 0)
                {
                    edits.Add(key);
                }
            }
        }

        int slots = Count(saved, "filament_colour");
        if (!saved.ContainsKey(DifferentSettings))
        {
            saved[DifferentSettings] = ConfigValue.Vector(Repeat(string.Empty, slots + 2));
        }

        // 在编耗材里改过的键记入该槽的差异记录（耗材基础已含这些值，第 4 条按"存前后不同"记录时不会再记）。
        if (src.Request.FilamentOverrides is { } recorded && saved.TryGetValue(DifferentSettings, out ConfigValue? ds) && ds.Elements.Count == slots + 2)
        {
            var entries = new List<string>(ds.Elements);
            for (int i = 0; i < recorded.Count && i < slots; i++)
            {
                if (recorded[i] is not { } fo)
                {
                    continue;
                }

                var sorted = new SortedSet<string>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, string> kv in fo)
                {
                    sorted.Add(kv.Key);
                }

                foreach (string key in sorted)
                {
                    entries[i + 1] = MarkDifferent(entries[i + 1], key);
                }
            }

            saved[DifferentSettings] = ConfigValue.Vector(entries);
        }

        // ④c：工艺变体键的改动分成共享改动（写进窄的所选工艺）与按头改动（宽布局 + 标记 + 尺寸戳），其余照 ④a 存。
        PerHeadPlan plan = PlanPerHead(state, vendor, saved, effective, edits, out Problem? planProblem);
        Problem? problem = planProblem ?? StoreNarrow(saved, plan, edits) ?? StoreEdits(saved, effective, edits) ?? StoreHeadValues(saved, plan);
        if (problem is not null)
        {
            errorCode = problem.Unsupported ? "Unsupported" : "ConfigurationInvalid";
            message = problem.Unsupported ? problem.Text : "Edited value cannot be stored in the project: " + problem.Text;
            return null;
        }

        // 差异记录全空也照原版写出（N + 2 个空串；原版补齐到 filament_count + 2，随工程配置写进 3MF）。
        // 独立用户耗材预设槽的差异项为空（原版多耗材分支没有父预设可比；重开时没有 inherits 的槽全取工程值，不丢改动）。
        if (saved.TryGetValue(DifferentSettings, out ConfigValue? finalDs) && finalDs.Elements.Count == src.Filaments.Count + 2
            && src.Filaments.Any(f => f.UserOrigin is { Parent: null }))
        {
            var entries = new List<string>(finalDs.Elements);
            for (int i = 0; i < src.Filaments.Count; i++)
            {
                if (src.Filaments[i].UserOrigin is { Parent: null })
                {
                    entries[i + 1] = string.Empty;
                }
            }

            saved[DifferentSettings] = ConfigValue.Vector(entries);
        }

        // U1-TCO 开关是工程级参数：全部 13 个照会话值写出，与选择时的基础层同值也写，重开不靠本机默认。
        foreach (U1tcoSwitches.Switch sw in U1tcoSwitches.All)
        {
            if (effective.TryGetValue(sw.Key, out string? switchText) && PresetSelection.Parse(sw.Key, switchText) is { } switchValue)
            {
                saved[sw.Key] = switchValue;
            }
        }

        saved.Remove(CalibrationKey);
        foreach (string retired in U1tcoSwitches.RetiredKeys)
        {
            saved.Remove(retired);   // 退役开关（负责人 12-18）：旧工程带来的值不写回
        }

        saved["project_schema_version"] = ConfigValue.Scalar(SchemaVersion(saved).ToString(CultureInfo.InvariantCulture));
        return Json(saved, version);
    }

    /// <summary>盘图：PNG 签名与 8 位 RGBA 检查，派生原版的 128 × 128 小图。失败时返回消息（InvalidArgument）。</summary>
    public static string? Thumbnail(byte[] png, out byte[] small)
    {
        ArgumentNullException.ThrowIfNull(png);
        small = [];
        if (!Mdl.ThreeMf.Write.PngThumbnail.HasSignature(png))
        {
            return "Plate thumbnail is not a PNG file";
        }

        if (!Mdl.ThreeMf.Write.PngThumbnail.TryDecodeRgba(png, out int w, out int h, out byte[] pixels))
        {
            return "Plate thumbnail must be an 8-bit RGBA, non-interlaced PNG";
        }

        // 原图小于 128 时原版的小图为全透明（块大小为 0，循环不执行）。
        if (!Mdl.ThreeMf.Write.PngThumbnail.TrySmall(w, h, pixels, out byte[] reduced))
        {
            reduced = new byte[Mdl.ThreeMf.Write.PngThumbnail.SmallSize * Mdl.ThreeMf.Write.PngThumbnail.SmallSize * 4];
        }

        small = Mdl.ThreeMf.Write.PngThumbnail.EncodeRgba(Mdl.ThreeMf.Write.PngThumbnail.SmallSize, Mdl.ThreeMf.Write.PngThumbnail.SmallSize, reduced);
        return null;
    }

    /// <summary>写好的临时文件重读并与会话比较（不同即不发布）：模型（对象、部件、实例、类型、名字、耗材、三角形数、涂色、世界包围盒 ±1e-4 mm）；工程配置按原版读法对照系统预设不得有被改回系统值的键（即每个改动都已记入
    /// different_settings_to_system），且槽耗材名不变。相同返回 null，否则返回差异。</summary>
    public static string? Verify(string path, DocumentState session, PresetTree tree, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(tree);
        // 校验重读按开关开读入：会话里的耗材号都已在导入时规整过，开时上限只会更大、不会改动它们；关着读会把自动生成的虚拟号规整为 0，刚以开关开导入的模型因此存不了。
        SessionOutcome reopened = DocumentImport.Run(DocumentState.Empty(DocumentMode.Model), new ImportRequest(path, -1) { AutoGenerateGradients = true }, cancel);
        if (reopened.State is not { } r)
        {
            return "Saved project does not reopen: " + reopened.Message;
        }

        if (CompareModel(session, r) is { } model)
        {
            return "Saved project would reopen with another model: " + model;
        }

        Dictionary<string, string> sessionMap = Map(session.Config);
        Dictionary<string, string> reopenedMap = Map(r.Config);
        foreach (string key in (string[])["filament_settings_id", "printer_settings_id", "print_settings_id"])
        {
            sessionMap.TryGetValue(key, out string? a);
            reopenedMap.TryGetValue(key, out string? b);
            if (a != b)
            {
                return "Saved project would reopen with another configuration: " + key + ": " + (a ?? "<absent>") + " != " + (b ?? "<absent>");
            }
        }

        // 用户工艺不在系统预设树里，原版 CLI 的读法不覆盖；只查打印机与系统工艺时。
        if (session.Presets?.Sources is { UserProcess: null })
        {
            byte[] bytes;
            try
            {
                bytes = ReadProjectSettings(path);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return "Saved project does not reopen: " + e.Message;
            }

            ConfigReadResult read = ConfigJsonFormat.Read(bytes, JsonDocumentKind.Project, ParseMode.Import, "project");
            if (read.Document is null || read.Diagnostics.HasErrors)
            {
                return "Saved project settings do not read back";
            }

            ProjectPresetLoad.Outcome o = ProjectPresetLoad.Apply(read.Document, tree, new ConfigDiagnostics());
            if (o.Structure is not null)
            {
                return "Saved project does not reopen with its presets: " + o.Detail;
            }

            if (o.Changed.Count > 0)
            {
                return "Saved project would reopen with another configuration: " + string.Join(", ", o.Changed) + " revert to the system preset";
            }
        }

        return null;
    }

    // ---- 改动存进宽形式 ----

    private sealed record Problem(string Text, bool Unsupported);

    // ---- 逐头工艺值 ----

    private sealed record HeadValue(int Head, string Variant, string Value);

    /// <summary>工艺变体键的存法：<see cref="Narrow"/> 为所选工艺（窄）的最终共享值，<see cref="Heads"/> 为用户在个别头上设的值。</summary>
    private sealed record PerHeadPlan(SortedDictionary<string, List<string>> Narrow, SortedDictionary<string, List<HeadValue>> Heads);

    /// <summary>
    /// 有效值与选择本身组合出的值比较，分出三种差别：(a) 没改；(b) 共享改动（所选工艺上改，原版改共享列，派生头也取改后的值）；(c) 头改动（只在个别头上设）。
    /// 每个键取读它的有效列中最多的值作共享改动候选，只有这样标记的头比不改共享值少时才算共享改动；定下共享改动后按选择重组一次（<see cref="PresetSelection.Recompose"/>），与有效值仍不同的列即头改动。
    /// 有效列数与组合列数不符的键不在这里处理（各头不同时回 Unsupported）。
    /// </summary>
    private static PerHeadPlan PlanPerHead(DocumentState state, VendorPresets vendor, Dictionary<string, ConfigValue> saved, Dictionary<string, string> effective,
        SortedSet<string> edits, out Problem? problem)
    {
        problem = null;
        var plan = new PerHeadPlan(new SortedDictionary<string, List<string>>(StringComparer.Ordinal), new SortedDictionary<string, List<HeadValue>>(StringComparer.Ordinal));
        var keys = new List<string>();
        foreach (string key in edits)
        {
            if (IsProcessValueKey(key) && saved.ContainsKey(key) && effective.ContainsKey(key))
            {
                keys.Add(key);
            }
        }

        if (keys.Count == 0 || state.Presets?.Sources is not { } src)
        {
            return plan;
        }

        string[] owners = Items(effective, "print_extruder_id") ?? [];
        string[] effectiveVariants = Items(effective, "print_extruder_variant") ?? [];
        string[] selectedVariants = [.. Elements(saved, "print_extruder_variant")];
        int n = effectiveVariants.Length;
        if (n == 0 || owners.Length != n || selectedVariants.Length == 0)
        {
            return plan;
        }

        Dictionary<string, ConfigValue>? baseline = PresetSelection.Recompose(state, new Dictionary<string, string>(), vendor, out string? why);
        if (baseline is null)
        {
            problem = new Problem("The preset selection cannot be composed again for the project: " + why, true);
            return plan;
        }

        // 有效列读所选工艺的哪一列：同变体的第一列，没有时第 0 列（原版列遍历的回退）。
        var column = new int[n];
        for (int c = 0; c < n; c++)
        {
            column[c] = Math.Max(0, Array.IndexOf(selectedVariants, effectiveVariants[c]));
        }

        var shared = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string key in keys)
        {
            string[]? e = Canonical(key, effective[key], n);
            string[]? b = baseline.TryGetValue(key, out ConfigValue? bv) ? Canonical(key, PresetSelection.Text(key, bv), n) : null;
            List<string> selected = SelectedValue(src, saved, key);
            if (e is null || b is null || selected.Count != selectedVariants.Length)
            {
                continue;
            }

            plan.Narrow[key] = selected;
            if (e.AsSpan().SequenceEqual(b))
            {
                continue;
            }

            string[] raw = Raw(key, effective[key], n);
            var candidate = new List<string>(selected);
            for (int j = 0; j < candidate.Count; j++)
            {
                if (Mode(e, column, j) is int k)
                {
                    candidate[j] = raw[k];
                }
            }

            // 线宽与流量无关：改过的共享列抄到其余共享列（各流量同值；照 Lix PerHeadProcess set_shared_value）。只改读到的那一列时，重开的 normalise 把各流量列统一成 Standard 列，
            // 存下的列与重开的不同，保存的重开核对因此拒存。
            if (PerHeadProcess.FlowIndependentKeys.Contains(key) && WrittenSharedColumn(candidate, selected, selectedVariants) is int written)
            {
                for (int j = 0; j < candidate.Count; j++)
                {
                    candidate[j] = candidate[written];
                }
            }

            string[]? candidateItems = Canonical(key, PresetSelection.Text(key, ConfigValue.Vector(candidate)), candidate.Count);
            string[]? selectedItems = Canonical(key, PresetSelection.Text(key, ConfigValue.Vector(selected)), selected.Count);
            if (candidateItems is null || selectedItems is null || candidateItems.AsSpan().SequenceEqual(selectedItems))
            {
                continue;
            }

            int keepShared = 0, editShared = 0;
            for (int c = 0; c < n; c++)
            {
                keepShared += e[c] == b[c] ? 0 : 1;
                editShared += e[c] == candidateItems[column[c]] ? 0 : 1;
            }

            if (editShared < keepShared)
            {
                plan.Narrow[key] = candidate;
                shared[key] = PresetSelection.Text(key, ConfigValue.Vector(candidate));
            }
        }

        Dictionary<string, ConfigValue>? recomposed = shared.Count == 0 ? baseline : PresetSelection.Recompose(state, shared, vendor, out why);
        if (recomposed is null)
        {
            problem = new Problem("The preset selection cannot be composed again for the project: " + why, true);
            return plan;
        }

        foreach (string key in plan.Narrow.Keys)
        {
            string[]? e = Canonical(key, effective[key], n);
            string[]? r = recomposed.TryGetValue(key, out ConfigValue? rv) ? Canonical(key, PresetSelection.Text(key, rv), n) : null;
            if (e is null || r is null)
            {
                problem = new Problem(key + ": per-head values cannot be compared with the composed selection", true);
                return plan;
            }

            string[] raw = Raw(key, effective[key], n);
            for (int c = 0; c < n; c++)
            {
                if (e[c] == r[c])
                {
                    continue;
                }

                if (!int.TryParse(owners[c], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) || id < 1 || Array.IndexOf(UniformKeys, key) >= 0)
                {
                    problem = new Problem("\"" + key + "\" cannot be set per tool head; tool heads with different values cannot be saved in a project.", true);
                    return plan;
                }

                if (!plan.Heads.TryGetValue(key, out List<HeadValue>? list))
                {
                    list = [];
                    plan.Heads[key] = list;
                }

                if (list.Find(x => x.Head == id - 1) is { } other)
                {
                    if (Canonical(key, other.Value, 1) is not { } o || o[0] != e[c])
                    {
                        problem = new Problem("Columns of one tool head have different values of \"" + key + "\"; one value is stored per tool head.", true);
                        return plan;
                    }

                    continue;
                }

                // 头值写进该头的所有列（Lix set_head_value）：该头其他列（如另一流量）的有效值须相同，否则存下会改掉没动的列。
                for (int c2 = 0; c2 < n; c2++)
                {
                    if (owners[c2] == owners[c] && e[c2] != e[c])
                    {
                        problem = new Problem("Columns of one tool head have different values of \"" + key + "\"; one value is stored per tool head.", true);
                        return plan;
                    }
                }

                list.Add(new HeadValue(id - 1, effectiveVariants[c], raw[c]));
            }
        }

        return plan;
    }

    /// <summary>所选工艺（窄）的 <paramref name="key"/>：组合出的工程值，选择请求有工艺覆盖值时取覆盖值（原版写进在编工艺；一个值时广播到各列）。</summary>
    private static List<string> SelectedValue(PresetSelectionSources src, Dictionary<string, ConfigValue> saved, string key)
    {
        if (src.Request.ProcessOverrides is { } overrides && overrides.TryGetValue(key, out string? text) && PresetSelection.Parse(key, text) is { } v)
        {
            int width = Elements(saved, key).Count;
            return Elements(v).Count == 1 && width > 1 ? [.. Enumerable.Repeat(Elements(v)[0], width)] : [.. Elements(v)];
        }

        return [.. Elements(saved, key)];
    }

    /// <summary>改过的共享列：与所选值不同的列，Standard 变体的优先（与重开时 normalise 取的列一致），其余取第一列；没改时 null。</summary>
    private static int? WrittenSharedColumn(List<string> candidate, List<string> selected, string[] variants)
    {
        int? first = null;
        for (int j = 0; j < candidate.Count && j < selected.Count; j++)
        {
            if (candidate[j] == selected[j])
            {
                continue;
            }

            if (j < variants.Length && variants[j] is "Direct Drive Standard" or "Bowden Standard")
            {
                return j;
            }

            first ??= j;
        }

        return first;
    }

    /// <summary>所选工艺第 <paramref name="j"/> 列的有效列中出现最多的值所在的第一列（同数取先出现的）；没有读这一列的有效列时 null。</summary>
    private static int? Mode(string[] items, int[] column, int j)
    {
        int? best = null;
        int bestCount = 0;
        for (int c = 0; c < items.Length; c++)
        {
            if (column[c] != j)
            {
                continue;
            }

            int count = 0;
            for (int d = 0; d < items.Length; d++)
            {
                count += column[d] == j && items[d] == items[c] ? 1 : 0;
            }

            if (count > bestCount)
            {
                best = c;
                bestCount = count;
            }
        }

        return best;
    }

    /// <summary>共享值写进所选工艺（窄），与组合出的值不同时记入 different_settings_to_system 的工艺项；这些键不再走 ④a 的列存法。</summary>
    private static Problem? StoreNarrow(Dictionary<string, ConfigValue> saved, PerHeadPlan plan, SortedSet<string> edits)
    {
        foreach (KeyValuePair<string, List<string>> kv in plan.Narrow)
        {
            ConfigValue before = saved[kv.Key];
            saved[kv.Key] = ConfigValue.Vector(kv.Value);
            edits.Remove(kv.Key);
            if (!before.Equals(saved[kv.Key]))
            {
                MarkProcess(saved, kv.Key);
            }
        }

        return null;
    }

    /// <summary>头改动存进宽布局（照 Lix PerHeadProcess widen / set_head_value / stamp_head）：所选工艺按打印机列
    /// widen，头值写进该头各列并标记，尺寸戳为该头喷嘴直径的微米数；改过的键与四个记账键记入 different_settings_to_system 的工艺项。</summary>
    private static Problem? StoreHeadValues(Dictionary<string, ConfigValue> saved, PerHeadPlan plan)
    {
        if (plan.Heads.Count == 0)
        {
            return null;
        }

        var heads = new SortedSet<int>();
        foreach (KeyValuePair<string, List<HeadValue>> kv in plan.Heads)
        {
            foreach (HeadValue h in kv.Value)
            {
                if (!PerHeadNormalise.SetHeadValue(saved, saved, h.Head, kv.Key, h.Variant, h.Value))
                {
                    return new Problem("Tool head " + Num(h.Head + 1) + " has no process column for \"" + kv.Key + "\"", true);
                }

                heads.Add(h.Head);
            }

            MarkProcess(saved, kv.Key);
        }

        IReadOnlyList<string> nozzles = Elements(saved, "nozzle_diameter");
        foreach (int head in heads)
        {
            int microns = head < nozzles.Count && double.TryParse(nozzles[head], NumberStyles.Float, CultureInfo.InvariantCulture, out double mm)
                && mm > 0 ? (int)Math.Floor((mm * 1000) + 0.5) : 0;   // 原版 lround（正数）
            PerHeadNormalise.StampHead(saved, head, microns);
        }

        foreach (string key in PerHeadBookkeeping)
        {
            MarkProcess(saved, key);
        }

        return null;
    }

    private static void MarkProcess(Dictionary<string, ConfigValue> saved, string key)
    {
        if (saved.TryGetValue(DifferentSettings, out ConfigValue? diff) && diff.Elements.Count >= 2)
        {
            var entries = new List<string>(diff.Elements);
            entries[0] = MarkDifferent(entries[0], key);
            saved[DifferentSettings] = ConfigValue.Vector(entries);
        }
    }

    /// <summary>盘向量键：每盘一项，项数与列（头、耗材、变体）无关。</summary>
    internal static bool IsPerPlate(string key) => KeyRegistry.Find(key) is { Expansion: VectorExpansion.PerPlate };

    private static bool IsProcessValueKey(string key) =>
        key is not ("print_extruder_id" or "print_extruder_variant" or "print_extruder_override" or "print_extruder_value_nozzle")
        && LixDefaults.TryGet(key, out LixDefaults.Entry e) && e.Load.Variant == "print";

    /// <summary>读入后的规范元素；一个元素时广播到 <paramref name="n"/> 列，个数不符时 null。</summary>
    private static string[]? Canonical(string key, string text, int n)
    {
        if (!NativeOptionCodec.TryGetItems(key, text, out string[] items))
        {
            return null;
        }

        return items.Length == n ? items : items.Length == 1 ? [.. Enumerable.Repeat(items[0], n)] : null;
    }

    /// <summary>原文元素（存进工程用）；一个元素时广播到 <paramref name="n"/> 列。</summary>
    private static string[] Raw(string key, string text, int n)
    {
        IReadOnlyList<string> items = PresetSelection.Parse(key, text) is { } v ? Elements(v) : [];
        return items.Count == n ? [.. items] : items.Count == 1 ? [.. Enumerable.Repeat(items[0], n)] : [.. Enumerable.Repeat(string.Empty, n)];
    }

    private static IReadOnlyList<string> Elements(ConfigValue v) => v.Shape == ValueShape.Vector ? v.Elements : [v.Text];

    private static IReadOnlyList<string> Elements(Dictionary<string, ConfigValue> d, string key) => d.TryGetValue(key, out ConfigValue? v) ? Elements(v) : [];

    internal sealed record Columns(string[] Owners, string[] Variants);

    private static Problem? StoreEdits(Dictionary<string, ConfigValue> saved, Dictionary<string, string> effective, SortedSet<string> edits)
    {
        Columns effectiveProcess = ColumnsOf(effective, "print_extruder_id", "print_extruder_variant");
        Columns effectivePrinter = ColumnsOf(effective, "printer_extruder_id", "printer_extruder_variant");
        Columns storedPrinter = ColumnsOf(saved, "printer_extruder_id", "printer_extruder_variant");
        Columns effectiveFilament = ColumnsOf(effective, "filament_self_index", ConfigTables.FilamentExtruderVariant);
        Columns storedFilament = ColumnsOf(saved, "filament_self_index", ConfigTables.FilamentExtruderVariant);
        var filamentKeys = new HashSet<string>(LixDefaults.KeysOfPresetType(PresetCombiner.Filament), StringComparer.Ordinal);
        var printKeys = new HashSet<string>(LixDefaults.KeysOfPresetType(PresetCombiner.Print), StringComparer.Ordinal);
        var printerKeys = new HashSet<string>(LixDefaults.KeysOfPresetType(PresetCombiner.Printer), StringComparer.Ordinal);
        foreach (string key in edits)
        {
            if (PresetSelection.Parse(key, effective[key]) is not { } value)
            {
                return new Problem(key + ": value cannot be read", false);
            }

            // 盘向量键（wipe_tower_x / wipe_tower_y，每盘一项）：原版整项写出工程配置里的向量，项数随盘数（加盘补项、删盘去项、拖塔 set_at 补到该盘），
            // 与文件原有的项数无关〔官方 2.4.1 PartPlate.cpp 4081–4097、4390–4403，GLCanvas3D.cpp 5937–5940；上游 OrcaSlicer 2.5 PartPlate.cpp 6336–6337、6769–6772 同〕。
            if (!saved.TryGetValue(key, out ConfigValue? before) || Array.IndexOf(ProjectColourKeys, key) >= 0 || IsPerPlate(key))
            {
                saved[key] = value;
                continue;
            }

            string variant = LixDefaults.TryGet(key, out LixDefaults.Entry e) ? e.Load.Variant : string.Empty;
            bool filament = filamentKeys.Contains(key) && !key.StartsWith("compatible_", StringComparison.Ordinal);
            IReadOnlyList<string> items = value.Shape == ValueShape.Vector ? value.Elements : [];
            bool perHead = !filament && variant == "print" && items.Count > 0 && !items.All(x => x == items[0]);
            if (perHead)
            {
                return new Problem("Tool heads with different values of \"" + key + "\" cannot be saved in a project by SliceCore yet.", true);
            }

            // 打印机变体键按 printer_extruder_id / printer_extruder_variant 分列，机器限值（printer2）每列两项（正常 / 静音）
            // （照 Lix ParameterUtils.cpp get_index_for_extruder_parameter：printer_options_with_variant_1 步长 1、_2 步长 2；OrcaSlicer 2.5 同）。
            // 官方 Snapmaker Orca 2.4.1 还没有打印机变体列，这套规则取自 Lix / 上游 2.5。
            string? problem = filament
                ? StoreColumn(saved, value, key, effectiveFilament, storedFilament, variant == "filament", byOwner: true)
                : variant is "printer" or "printer2"
                    ? StoreColumn(saved, value, key, effectivePrinter, variant == "printer2" ? ReadPositions(effectivePrinter, storedPrinter) : storedPrinter, true,
                        byOwner: false, stride: variant == "printer2" ? 2 : 1)
                    : StoreColumn(saved, value, key, effectiveProcess, ColumnsOf(saved, "print_extruder_id", "print_extruder_variant"), variant == "print", byOwner: false);
            if (problem is not null)
            {
                return new Problem(problem, false);
            }

            if (!saved.TryGetValue(DifferentSettings, out ConfigValue? diff) || diff.Elements.Count < 2 || before.Equals(saved[key]))
            {
                continue;
            }

            var entries = new List<string>(diff.Elements);
            if (printKeys.Contains(key))
            {
                entries[0] = MarkDifferent(entries[0], key);
            }
            else if (printerKeys.Contains(key))
            {
                entries[^1] = MarkDifferent(entries[^1], key);
            }
            else if (filament)
            {
                IReadOnlyList<string> oldItems = before.Shape == ValueShape.Vector ? before.Elements : [];
                IReadOnlyList<string> newItems = saved[key].Shape == ValueShape.Vector ? saved[key].Elements : [];
                for (int j = 0; j < newItems.Count; j++)
                {
                    if (j < oldItems.Count && oldItems[j] == newItems[j])
                    {
                        continue;
                    }

                    // 第 j 列属于 owners[j]（从 1 起）号耗材（按变体分列时），否则 j + 1 号。
                    int index = j + 1;
                    if (newItems.Count == storedFilament.Owners.Length && storedFilament.Owners[j].Length > 0)
                    {
                        index = int.Parse(storedFilament.Owners[j], NumberStyles.Integer, CultureInfo.InvariantCulture);
                    }

                    if (index >= 1 && index + 1 < entries.Count)
                    {
                        entries[index] = MarkDifferent(entries[index], key);
                    }
                }
            }

            saved[DifferentSettings] = ConfigValue.Vector(entries);
        }

        return null;
    }

    /// <summary>一个有效值存进宽形式：按列存的键，每个存储列取同变体（按耗材或该变体在存储中出现不止一次时还须同主人）的有效列，这些有效列须取值相同；没有对应有效列的存储列不动。其余向量：长度相同整体替换，否则各值须相同、广播到每一项。<paramref
    /// name="stride"/> 为每列的项数（机器限值 2：正常 / 静音）：按列存时整组搬，不按列存时以组为单位比较、广播。</summary>
    internal static string? StoreColumn(Dictionary<string, ConfigValue> saved, ConfigValue value, string key, Columns effective, Columns stored, bool perColumn, bool byOwner,
        int stride = 1)
    {
        ConfigValue target = saved[key];
        if (target.Shape != ValueShape.Vector || value.Shape != ValueShape.Vector || value.Elements.Count == 0)
        {
            saved[key] = value;
            return null;
        }

        IReadOnlyList<string> items = value.Elements;
        var t = new List<string>(target.Elements);
        if (perColumn && stored.Variants.Length > 0 && t.Count == stride * stored.Variants.Length && items.Count == stride * effective.Variants.Length)
        {
            for (int j = 0; j < stored.Variants.Length; j++)
            {
                bool split = byOwner || Array.FindAll(stored.Variants, v => v == stored.Variants[j]).Length > 1;
                var same = new List<int>();
                for (int k = 0; k < effective.Variants.Length; k++)
                {
                    if (effective.Variants[k] == stored.Variants[j] && (!split || effective.Owners[k] == stored.Owners[j]))
                    {
                        same.Add(k);
                    }
                }

                if (same.Count == 0)
                {
                    continue;
                }

                foreach (int k in same)
                {
                    for (int s = 0; s < stride; s++)
                    {
                        if (items[(k * stride) + s] != items[(same[0] * stride) + s])
                        {
                            return key + ": " + (byOwner ? "filament " + stored.Owners[j] : "heads") + " using " + stored.Variants[j]
                                + " have different values; one value is stored per " + (byOwner ? "filament variant" : "extruder variant");
                        }
                    }
                }

                for (int s = 0; s < stride; s++)
                {
                    t[(j * stride) + s] = items[(same[0] * stride) + s];
                }
            }

            saved[key] = ConfigValue.Vector(t);
            return null;
        }

        if (items.Count == t.Count)
        {
            saved[key] = value;
            return null;
        }

        int group = stride > 1 && items.Count % stride == 0 && t.Count % stride == 0 ? stride : 1;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] != items[i % group])
            {
                return key + ": " + items.Count.ToString(CultureInfo.InvariantCulture) + " different values cannot be stored in "
                    + t.Count.ToString(CultureInfo.InvariantCulture) + " value(s)";
            }
        }

        var broadcast = new List<string>(t.Count);
        for (int i = 0; i < t.Count; i++)
        {
            broadcast.Add(items[i % group]);
        }

        saved[key] = ConfigValue.Vector(broadcast);
        return null;
    }

    /// <summary>
    /// 机器限值（printer2）读的是哪几列：原版先把 printer_options_with_variant_1 收窄到各头，再以收窄后的 id / 变体表给 printer_options_with_variant_2 定列（本引擎
    /// PresetCombiner.ExtruderPass.NarrowMachine 照做），
    /// 所以第 k 个头读宽形式的第 k 组，而不是它自己 id / 变体那一列。存回时照读的位置写，重开才与会话相同；其余存储列不动（标成不会匹配的空变体）。
    /// </summary>
    internal static Columns ReadPositions(Columns effective, Columns stored)
    {
        var owners = new string[stored.Variants.Length];
        var variants = new string[stored.Variants.Length];
        for (int j = 0; j < variants.Length; j++)
        {
            (owners[j], variants[j]) = j < effective.Variants.Length ? (effective.Owners[j], effective.Variants[j]) : (string.Empty, "\0");
        }

        return new Columns(owners, variants);
    }

    /// <summary>列的主人（头号 / 耗材号）与变体名；两者长度不同时主人全空。</summary>
    internal static Columns ColumnsOf(Dictionary<string, ConfigValue> config, string ownerKey, string variantKey)
    {
        string[] variants = config.TryGetValue(variantKey, out ConfigValue? v) && v.Shape == ValueShape.Vector ? [.. v.Elements] : [];
        string[] owners = config.TryGetValue(ownerKey, out ConfigValue? o) && o.Shape == ValueShape.Vector ? [.. o.Elements] : [];
        return new Columns(owners.Length == variants.Length ? owners : Repeat(string.Empty, variants.Length).ToArray(), variants);
    }

    internal static Columns ColumnsOf(Dictionary<string, string> config, string ownerKey, string variantKey)
    {
        var d = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
        foreach (string key in (string[])[ownerKey, variantKey])
        {
            if (config.TryGetValue(key, out string? text) && PresetSelection.Parse(key, text) is { } v)
            {
                d[key] = v;
            }
        }

        return ColumnsOf(d, ownerKey, variantKey);
    }

    private static string MarkDifferent(string entry, string key)
    {
        if (Array.IndexOf(entry.Split(';'), key) >= 0)
        {
            return entry;
        }

        return entry.Length == 0 ? key : entry + ";" + key;
    }

    /// <summary>照 Lix project_schema_version_for：耗材变体列多于耗材数，或某个按工艺变体存的键（id、变体两键除外）不止一个值时为 2，否则 1。</summary>
    private static int SchemaVersion(Dictionary<string, ConfigValue> config)
    {
        int filaments = Math.Max(Count(config, "filament_colour"), Count(config, "filament_settings_id"));
        if (Count(config, ConfigTables.FilamentExtruderVariant) > Math.Max(filaments, 1))
        {
            return 2;
        }

        foreach (KeyValuePair<string, ConfigValue> kv in config)
        {
            if (kv.Key is "print_extruder_id" or "print_extruder_variant" || !LixDefaults.TryGet(kv.Key, out LixDefaults.Entry e) || e.Load.Variant != "print")
            {
                continue;
            }

            if (kv.Value.Shape == ValueShape.Vector && kv.Value.Elements.Count > 1)
            {
                return 2;
            }
        }

        return 1;
    }

    // ---- save_to_json ----

    /// <summary>
    /// 照 Lix Config.cpp save_to_json：键按字节序（nlohmann 的 std::map），头三项 version / name / from 同列；字符串标量写原值
    /// （bed_custom_texture、bed_custom_model 写转义后的序列化文本），其他标量写序列化文本；scalar_when_uniform 的向量各项相同写一个值，
    /// 否则写各项的数组。dump(1, '\t')，不转义非 ASCII，末尾换行。
    /// </summary>
    internal static byte[] Json(Dictionary<string, ConfigValue> config, string version, string name = "project_settings")
    {
        var entries = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["version"] = version,
            ["name"] = name,
            ["from"] = "project",
        };
        foreach (KeyValuePair<string, ConfigValue> kv in config)
        {
            LixDefaults.TryGet(kv.Key, out LixDefaults.Entry? e);
            ConfigValue v = kv.Value;
            if (v.Shape != ValueShape.Vector)
            {
                string text = v.Text;
                if (kv.Key is "bed_custom_texture" or "bed_custom_model")
                {
                    text = ConfigTextCodec.EscapeCStyle(text);
                }

                entries[kv.Key] = text;
            }
            else if (e is { ScalarWhenUniform: true } && v.Elements.Count > 0 && v.Elements.All(x => x == v.Elements[0]))
            {
                entries[kv.Key] = v.Elements[0];
            }
            else
            {
                entries[kv.Key] = v.Elements;
            }
        }

        var sb = new StringBuilder();
        sb.Append("{\n");
        int i = 0;
        foreach (KeyValuePair<string, object> kv in entries)
        {
            sb.Append('\t');
            Quote(sb, kv.Key);
            sb.Append(": ");
            if (kv.Value is string s)
            {
                Quote(sb, s);
            }
            else
            {
                var list = (IReadOnlyList<string>)kv.Value;
                if (list.Count == 0)
                {
                    sb.Append("[]");
                }
                else
                {
                    sb.Append("[\n");
                    for (int k = 0; k < list.Count; k++)
                    {
                        sb.Append("\t\t");
                        Quote(sb, list[k]);
                        sb.Append(k + 1 < list.Count ? ",\n" : "\n");
                    }

                    sb.Append("\t]");
                }
            }

            sb.Append(++i < entries.Count ? ",\n" : "\n");
        }

        sb.Append("}\n");
        return new UTF8Encoding(false).GetBytes(sb.ToString());
    }

    /// <summary>nlohmann 的字符串转义：引号、反斜杠、\b \f \n \r \t，其余控制字符 \u00xx（小写十六进制）。</summary>
    private static void Quote(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        sb.Append('"');
    }

    // ---- 模型比较 ----

    private static string? CompareModel(DocumentState expected, DocumentState actual)
    {
        if (expected.Objects.Length != actual.Objects.Length)
        {
            return "object count " + Num(expected.Objects.Length) + " != " + Num(actual.Objects.Length);
        }

        for (int o = 0; o < expected.Objects.Length; o++)
        {
            DocumentObject e = expected.Objects[o];
            DocumentObject a = actual.Objects[o];
            string where = "object " + Num(o + 1) + " (" + e.Name + ")";
            if (e.Name != a.Name)
            {
                return where + ": name \"" + a.Name + "\"";
            }

            if (e.Volumes.Length != a.Volumes.Length)
            {
                return where + ": part count";
            }

            if (e.Instances.Length != a.Instances.Length)
            {
                return where + ": instance count";
            }

            if (Extruder(e.Config) != Extruder(a.Config))
            {
                return where + ": filament";
            }

            for (int v = 0; v < e.Volumes.Length; v++)
            {
                DocumentVolume ev = e.Volumes[v];
                DocumentVolume av = a.Volumes[v];
                string part = where + " part " + Num(v + 1) + " (" + ev.Name + ")";
                if (ev.Type != av.Type || ev.Name != av.Name)
                {
                    return part + ": type or name";
                }

                if (Extruder(ev.Config) != Extruder(av.Config))
                {
                    return part + ": filament";
                }

                if (ev.Mesh.TriangleCount != av.Mesh.TriangleCount)
                {
                    return part + ": triangle count";
                }

                if (!SamePaint(ev.PaintColor, av.PaintColor) || ev.OtherPaint.Count != av.OtherPaint.Count)
                {
                    return part + ": annotated facets";
                }

                foreach (KeyValuePair<string, System.Collections.Immutable.ImmutableArray<string?>> kv in ev.OtherPaint)
                {
                    if (!av.OtherPaint.TryGetValue(kv.Key, out System.Collections.Immutable.ImmutableArray<string?> other) || !SamePaint(kv.Value, other))
                    {
                        return part + ": annotated facets";
                    }
                }

                if (!SameEmboss(ev.Emboss, av.Emboss))
                {
                    return part + ": text or SVG metadata";
                }
            }

            for (int i = 0; i < e.Instances.Length; i++)
            {
                var eb = PlateLayout.WorldBounds(e, e.Instances[i], modelPartsOnly: false);
                var ab = PlateLayout.WorldBounds(a, a.Instances[i], modelPartsOnly: false);
                if (eb.HasValue != ab.HasValue || (eb is { } x && ab is { } y
                    && (Far(x.MinX, y.MinX) || Far(x.MinY, y.MinY) || Far(x.MinZ, y.MinZ) || Far(x.MaxX, y.MaxX) || Far(x.MaxY, y.MaxY) || Far(x.MaxZ, y.MaxZ))))
                {
                    return where + " instance " + Num(i + 1) + ": position";
                }
            }
        }

        return DecalCompare.Difference(expected, actual);
    }

    private static bool Far(double a, double b) => Math.Abs(a - b) >= 1e-4;

    /// <summary>透传的浮雕元数据相同：元素原文序列序数相等、文件路径与字节相等。</summary>
    private static bool SameEmboss(EmbossPassthrough? a, EmbossPassthrough? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        if (a.Elements.Length != b.Elements.Length || a.Files.Length != b.Files.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Elements.Length; i++)
        {
            if (!string.Equals(a.Elements[i], b.Elements[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        for (int i = 0; i < a.Files.Length; i++)
        {
            if (!string.Equals(a.Files[i].Path, b.Files[i].Path, StringComparison.Ordinal) || !a.Files[i].Bytes.AsSpan().SequenceEqual(b.Files[i].Bytes.AsSpan()))
            {
                return false;
            }
        }

        return true;
    }

    private static string Extruder(System.Collections.Immutable.ImmutableSortedDictionary<string, string> config) =>
        config.TryGetValue("extruder", out string? v) ? v : "0";

    private static bool SamePaint(System.Collections.Immutable.ImmutableArray<string?> a, System.Collections.Immutable.ImmutableArray<string?> b)
    {
        bool aEmpty = a.IsDefaultOrEmpty || a.All(string.IsNullOrEmpty);
        bool bEmpty = b.IsDefaultOrEmpty || b.All(string.IsNullOrEmpty);
        if (aEmpty || bEmpty)
        {
            return aEmpty == bEmpty;
        }

        if (a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            if ((a[i] ?? string.Empty) != (b[i] ?? string.Empty))
            {
                return false;
            }
        }

        return true;
    }

    // ---- 小工具 ----

    internal static byte[] ReadProjectSettings(string path)
    {
        using var zip = System.IO.Compression.ZipFile.OpenRead(path);
        foreach (System.IO.Compression.ZipArchiveEntry entry in zip.Entries)
        {
            if (string.Equals(entry.FullName, Mdl.ThreeMf.Write.ProjectFileParts.ProjectSettingsEntry, StringComparison.OrdinalIgnoreCase))
            {
                using Stream s = entry.Open();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }

        throw new InvalidDataException("project_settings.config is missing");
    }

    private static Dictionary<string, string> Map(SessionConfig config)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in config.Entries)
        {
            map[kv.Key] = kv.Value;
        }

        return map;
    }

    private static string[]? Items(Dictionary<string, string> map, string key) =>
        map.TryGetValue(key, out string? text) && NativeOptionCodec.TryGetItems(key, text, out string[] items) ? items : null;

    private static int Count(Dictionary<string, ConfigValue> d, string key) =>
        d.TryGetValue(key, out ConfigValue? v) ? (v.Shape == ValueShape.Vector ? v.Elements.Count : 1) : 0;

    private static List<string> Repeat(string v, int n)
    {
        var list = new List<string>(n);
        for (int i = 0; i < n; i++)
        {
            list.Add(v);
        }

        return list;
    }

    private static string Num(int v) => v.ToString(CultureInfo.InvariantCulture);
}
