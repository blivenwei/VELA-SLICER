using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Text.Json;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Session;

/// <summary>
/// 读工程后的逐头组合（<c>import</c> 的 <c>processFollowsNozzle</c> / <c>nozzleFilamentEnabled</c>）：照原版打开工程的次序（Lix
/// <c>load_config_file_config</c>、<c>load_external_config</c>、<c>full_config_for_print(true)</c>）：
/// 工程里的打印机、工艺、各槽耗材按其系统父预设加上工程里改过的键（即在编预设），交 select-presets 同一套组合（<see cref="PresetSelection.Select"/>）；会话配置换成组合结果，选择状态随之建立。
/// 组合不了的情形与 select-presets 一样回 Unsupported（手选、流量选择、Hybrid、每头层高等），不悄悄留下未组合的列。
/// </summary>
public static class ProjectOpen
{
    private const string DifferentSettings = "different_settings_to_system";
    private const string NozzleKey = "print_extruder_value_nozzle";

    /// <summary>换了基础的打印机、工艺不取工程值的变体列布局键。</summary>
    private static readonly string[] SubstituteLayoutKeys =
        ["print_extruder_id", "print_extruder_variant", "printer_extruder_id", "printer_extruder_variant", "extruder_variant_list"];

    /// <summary>不作为覆盖值的键：预设身份与兼容条件、耗材列的结构键（由所选预设决定）。</summary>
    private static readonly string[] Identity =
    [
        "inherits", "print_settings_id", "printer_settings_id", "filament_settings_id", "compatible_printers", "compatible_printers_condition",
        "compatible_prints", "compatible_prints_condition", "filament_self_index", "filament_extruder_variant", "filament_ids", "different_settings_to_system",
    ];

    /// <summary>
    /// <paramref name="imported"/> 为 <see cref="DocumentImport.Run"/> 读 <paramref name="path"/> 的成功结果。只含几何的文件不变；带设置的 3MF 组合后返回新结果，失败时返回失败的结果（调用方不换入）。
    /// <paramref name="overlayPlate"/> 为 false 时（工程模式）只一块盘也不把盘层配置盖到组合结果上：盘配置在按盘派生时叠放。<paramref name="displayName"/> 为内嵌耗材预设改名用的文件名；为
    /// null 时取 <paramref name="path"/> 的文件名。
    /// <paramref name="userFilaments"/> 为本机的用户耗材预设：槽的原名是其中一份时槽认作这份用户预设（名字不变，工程值与它不同的键作为该槽的改动）；null 时不处理。
    /// </summary>
    public static SessionOutcome Compose(SessionOutcome imported, string path, bool processFollowsNozzle, bool nozzleFilamentEnabled, PresetLibrary library,
        bool overlayPlate = true, string? displayName = null, ProjectUserFilaments? userFilaments = null, IReadOnlyDictionary<string, string>? switchDefaults = null)
    {
        ArgumentNullException.ThrowIfNull(imported);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(library);
        if (!imported.Succeeded || imported.GeometryOnly || imported.State is not { } state || state.Source is null)
        {
            return imported;
        }

        byte[] bytes;
        try
        {
            // 没有工程设置（Metadata/project_settings.config）的 3MF 只读模型，不载预设，导入结果不变。
            if (!HasProjectSettings(path))
            {
                return imported;
            }

            bytes = ProjectSave.ReadProjectSettings(path);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return SessionOutcome.Fail("ImportFailed", "Project settings could not be read");
        }

        ConfigReadResult read = ConfigJsonFormat.Read(bytes, JsonDocumentKind.Project, ParseMode.Import, "project");
        if (read.Document is null || read.Diagnostics.HasErrors)
        {
            return SessionOutcome.Fail("ImportFailed", "Project settings could not be read");
        }

        // 未知枚举值、可替换的布尔与数字前缀照原版换成缺省，与导入时 SessionConfig.FromFileConfig 换的一致；Replaced 已由导入记入导入报告，这里不重复记。
        var file = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, ConfigValue> kv in LixDefaults.ReplaceUnknownEnums(read.Document, "project", new ImportReport()).Entries)
        {
            file[kv.Key] = kv.Value;
        }

        // 混色定义串取导入的结果：开关关时导入已照原版 GUI 同步丢掉自动行（DocumentImport.WithoutAutoMixRows），组合不再从文件读回自动行。
        if (file.ContainsKey("mixed_filament_definitions") && state.Config.TryGet("mixed_filament_definitions", out string importedDefs)
            && PresetSelection.Parse("mixed_filament_definitions", importedDefs) is { } defsValue)
        {
            file["mixed_filament_definitions"] = defsValue;
        }

        // Snapmaker Orca 2.4 的流量键先改写成变体列，再数耗材列（照 Lix PresetBundle.cpp）。
        SnapmakerFlowCompat.Normalize(file);

        // 没有尺寸戳的头值按工程自己的喷嘴打戳，并记入工艺的差异记录。
        if (PerHeadNormalise.StampUnknown(file, Microns(file)) && file.TryGetValue(DifferentSettings, out ConfigValue? ds) && Elements(ds).Count > 0)
        {
            var entries = new List<string>(Elements(ds));
            if (Array.IndexOf(entries[0].Split(';'), NozzleKey) < 0)
            {
                entries[0] = entries[0].Length == 0 ? NozzleKey : entries[0] + ";" + NozzleKey;
            }

            file[DifferentSettings] = ConfigValue.Vector(entries);
        }

        IReadOnlyList<string> group = Elements(file, "inherits_group");
        IReadOnlyList<string> filamentIds = Elements(file, "filament_settings_id");
        string printerName = group.Count > 0 && group[^1].Length > 0 ? group[^1] : Text(file, "printer_settings_id");
        string processName = group.Count > 0 && group[0].Length > 0 ? group[0] : Text(file, "print_settings_id");
        // 预设库里没有工程的打印机预设（用户改名的打印机预设）：原版以工程值另建外部预设"原名(文件名)"，打印值即工程值。这里组合的基础取同型号、同喷嘴的内置打印机，工程里的打印机值全部作为改动。
        bool printerSubstituted = false;
        VendorPresets? vendor = FindVendor(library, printerName);
        if (vendor is null)
        {
            if (FallbackPrinter(library, file) is not { } fallbackPrinter)
            {
                return SessionOutcome.Fail("Unsupported", "Project printer preset \"" + printerName + "\" is not a bundled system preset");
            }

            (vendor, printerName) = fallbackPrinter;
            printerSubstituted = true;
        }

        // 打印机、工艺：未列入差异记录的键取系统预设，工艺再 normalise（原版读工程，ProjectPresetLoad）。
        ConfigDocument.Builder b = ConfigDocument.CreateBuilder();
        foreach (KeyValuePair<string, ConfigValue> kv in file)
        {
            b.Set(kv.Key, kv.Value);
        }

        ProjectPresetLoad.Outcome loaded = ProjectPresetLoad.Apply(b.Build(), vendor.Tree, new ConfigDiagnostics());
        if (loaded.Document is null)
        {
            return SessionOutcome.Fail("Unsupported", "Project presets cannot be read as the original reads them: " + loaded.Detail);
        }

        var edited = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, ConfigValue> kv in loaded.Document.Entries)
        {
            edited[kv.Key] = kv.Value;
        }

        // 组合前清掉尺寸戳与当前喷嘴不符的头值（drop_inactive）。
        PerHeadNormalise.DropInactive(edited, Microns(edited));

        var diagnostics = new ConfigDiagnostics();
        if (vendor.Tree.Find(PresetCategory.Machine, printerName) is not { Instantiable: true } printer)
        {
            return SessionOutcome.Fail("Unsupported", "Project printer preset \"" + printerName + "\" is not a bundled system preset");
        }

        // 预设库里没有工程的工艺预设（用户改名的工艺）：原版同样另建外部预设"原名(文件名)"。组合的基础取打印机的 default_print_profile，工程的工艺值全部作为改动。
        bool processSubstituted = false;
        if (vendor.Tree.Find(PresetCategory.Process, processName) is not { Instantiable: true } process)
        {
            string fallbackProcess = VendorPresets.RawString(printer, "default_print_profile");
            if (fallbackProcess.Length == 0 || vendor.Tree.Find(PresetCategory.Process, fallbackProcess) is not { Instantiable: true } found)
            {
                return SessionOutcome.Fail("Unsupported", "Project process preset \"" + processName + "\" is not a bundled system preset");
            }

            (processName, process) = (found.Name, found);
            processSubstituted = true;
        }

        // 文件差异记录里列了的键保留文件值（没列的已取系统预设值）。换了基础的打印机、工艺：工程值不是相对所选内置预设写的，全部键都按列入差异记录处理（耗材同理）。
        IReadOnlyList<string> recorded = Elements(file, "different_settings_to_system");
        HashSet<string> Listed(int index) =>
            new(index >= 0 && index < recorded.Count ? ProjectPresetLoad.UnescapeStrings(recorded[index]) : [], StringComparer.Ordinal);
        HashSet<string> AllKeys()
        {
            var all = new HashSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, ConfigValue> kv in edited)
            {
                all.Add(kv.Key);
            }

            return all;
        }

        Dictionary<string, string> printerOverrides = Changed(edited, PresetCombiner.Loaded(printer, PresetCombiner.Printer, diagnostics, withSafetyKeys: true), printer,
            printerSubstituted ? AllKeys() : Listed(recorded.Count - 1));
        Dictionary<string, ConfigValue> systemProcess = PresetCombiner.Loaded(process, PresetCombiner.Print, diagnostics, withSafetyKeys: true);
        Dictionary<string, string> processOverrides = Changed(edited, systemProcess, process, processSubstituted ? AllKeys() : Listed(0));

        // 换了基础时变体列的布局键（id / 变体名）取所选内置预设的：工程的列布局是相对它自己的预设写的（如 Snapmaker Orca 2.2 写的单列
        // print_extruder_id），照搬会与内置预设的逐头列冲突。
        foreach (string key in SubstituteLayoutKeys)
        {
            if (printerSubstituted)
            {
                printerOverrides.Remove(key);
            }

            if (processSubstituted)
            {
                processOverrides.Remove(key);
            }
        }

        // 去掉头值后的工艺改动（窄）：会话记下的选择用它，保存时按它重组的结果才是"没改"的基准，文件里的头值仍算用户按头设的值。
        var narrowed = new Dictionary<string, ConfigValue>(edited, StringComparer.Ordinal);
        PerHeadNormalise.StripHeadValues(narrowed);
        Dictionary<string, string> sharedOverrides = Changed(narrowed, systemProcess);
        if (processSubstituted)
        {
            foreach (string key in SubstituteLayoutKeys)
            {
                sharedOverrides.Remove(key);
            }
        }

        // 各槽耗材：系统父预设加上该槽改过的键。
        var filaments = new List<string>(filamentIds.Count);
        var filamentOverrides = new List<IReadOnlyDictionary<string, string>?>(filamentIds.Count);
        IReadOnlyList<string> selfIndex = Elements(file, ConfigTables.FilamentSelfIndex);
        IReadOnlyList<string> different = Elements(file, DifferentSettings);
        var substituted = new HashSet<int>();
        IReadOnlyList<ResolvedPreset> users = userFilaments?.Resolve(vendor) ?? [];
        var usedUsers = new List<ResolvedPreset>();
        var userSlots = new Dictionary<int, string>();
        for (int i = 0; i < filamentIds.Count; i++)
        {
            // 该槽的差异记录（第 i+1 项）：未列入的键取系统预设，与打印机、工艺同理；没有记录时全取系统预设。
            var changedKeys = new HashSet<string>(StringComparer.Ordinal);
            if (different.Count == filamentIds.Count + 2)
            {
                foreach (string k in ProjectPresetLoad.UnescapeStrings(different[i + 1]))
                {
                    changedKeys.Add(k);
                }
            }

            // 原名是本机的用户耗材预设（系统预设里没有这个名字）：槽认作它。
            if (users.Count > 0 && vendor.Tree.Find(PresetCategory.Filament, filamentIds[i]) is null && FindUser(users, filamentIds[i]) is { } user)
            {
                string fileInherits = i + 1 < group.Count ? group[i + 1] : string.Empty;
                if (UserSlotChanged(file, i, filamentIds.Count, selfIndex, changedKeys, user, fileInherits.Length > 0 ? vendor.Tree.Find(PresetCategory.Filament, fileInherits) : null,
                        diagnostics, out string? userProblem) is not { } uo)
                {
                    return SessionOutcome.Fail("Unsupported", userProblem!);
                }

                filaments.Add(user.Name);
                filamentOverrides.Add(uo.Count > 0 ? uo : null);
                userSlots[i] = user.UserOrigin?.Inherits ?? string.Empty;
                if (!usedUsers.Contains(user))
                {
                    usedUsers.Add(user);
                }

                continue;
            }

            string name = i + 1 < group.Count && group[i + 1].Length > 0 ? group[i + 1] : filamentIds[i];
            if (vendor.Tree.Find(PresetCategory.Filament, name) is not { Instantiable: true } filament)
            {
                // 预设库里没有的耗材预设（Snapmaker Space 下载的工程常带 OrcaFilamentLibrary 的 "Generic PLA @System"，本引擎只带 Snapmaker 厂商）：原版以工程值另建外部预设"原名(文件名)"。
                // 这里同样保留工程里该槽的全部耗材值，组合的基础取同族的内置耗材。
                if (FallbackFilament(vendor.Tree, name, Elements(file, "filament_type"), i) is not { } fallback)
                {
                    return SessionOutcome.Fail("Unsupported", "Project filament preset \"" + name + "\" is not a bundled system preset");
                }

                (name, filament) = fallback;
                substituted.Add(i);
                changedKeys.Clear();
                foreach (KeyValuePair<string, ConfigValue> kv in PresetCombiner.Loaded(filament, PresetCombiner.Filament, diagnostics, withSafetyKeys: true))
                {
                    changedKeys.Add(kv.Key);
                }
            }

            filaments.Add(name);
            if (FilamentChanged(file, i, filamentIds.Count, selfIndex, changedKeys, PresetCombiner.Loaded(filament, PresetCombiner.Filament, diagnostics, withSafetyKeys: true), substituted.Contains(i), out string? bad) is not { } fo)
            {
                return SessionOutcome.Fail("Unsupported", bad!);
            }

            filamentOverrides.Add(fo.Count > 0 ? fo : null);
        }

        Dictionary<string, string> session = Map(state.Config);
        List<int>? maps = Ints(session, "filament_map", filaments.Count);
        List<int>? volumes = Ints(session, "filament_volume_map", filaments.Count);
        var project = new Dictionary<string, string>(StringComparer.Ordinal);
        if (session.TryGetValue("curr_bed_type", out string? bed))
        {
            project["curr_bed_type"] = bed;   // 打开工程不换热床（选择在打印机变了时才用缺省板）
        }

        var request = new PresetSelectionRequest(vendor.Vendor, printerName, processName, filaments, maps, volumes, processFollowsNozzle, nozzleFilamentEnabled,
            printerOverrides.Count > 0 ? printerOverrides : null, processOverrides.Count > 0 ? processOverrides : null, project, null, null)
        {
            FilamentOverrides = filamentOverrides,
            FromProject = true,
            ProjectNames = SelectedNames(path, displayName ?? Path.GetFileName(path), file, printerName, processName, filaments, filamentOverrides, substituted, userSlots,
                printerSubstituted, processSubstituted),
            ProjectFileValues = FileProjectValues(file),
            SwitchDefaults = SwitchValues(file, switchDefaults),
        };
        // 补出的槽（每喷嘴一个耗材）照原版 auto_flush 重算冲刷量，要 worker 的 flush 数据（与 select-presets 同一来源；无 --resources 时为 null）。
        SessionOutcome composed = PresetSelection.Select(state, request, RequestJson(request), vendor.With(usedUsers), SessionResources.FlushDataDir);
        if (!composed.Succeeded || composed.State is not { } next)
        {
            return SessionOutcome.Fail(composed.ErrorCode, "Project cannot be composed per tool head: " + composed.Message);
        }

        // 补槽后各盘的耗材映射改到新槽数（照 Lix PartPlate.cpp set_filament_count）。
        if (NativeOptionCodec.TryGetItems("filament_settings_id", Map(next.Config).GetValueOrDefault("filament_settings_id", string.Empty), out string[] slotNames)
            && slotNames.Length > 0)
        {
            next = next with { Plates = ResizePlateMaps(next.Plates, slotNames.Length) };
        }

        // 记下的选择换成窄的工艺改动（组合用的是带头值的宽改动），保存时据此重组不含头值的基准。
        if (next.Presets is { Sources: { } sources } presets)
        {
            next = next with
            {
                Presets = presets with
                {
                    Sources = sources with
                    {
                        Request = sources.Request with { ProcessOverrides = sharedOverrides.Count > 0 ? sharedOverrides : null },
                        UserOverlay = ProjectConfigEdit.InUse(usedUsers, sources.Filaments),
                    },
                },
            };
        }

        // 导入时并入的所选盘盘层配置（只一块盘时）在组合后重新盖上，盘配置仍覆盖工程配置；选择的基础层同样盖上，盘层的键不算改动。
        if (overlayPlate && next.Plates.Length == 1 && next.Plates[0].Config.Count > 0)
        {
            next = next with
            {
                Config = next.Config.Overlay(next.Plates[0].Config),
                Presets = next.Presets is { } p ? p with { BaseLayer = p.BaseLayer.Overlay(next.Plates[0].Config) } : null,
            };
        }

        return SessionOutcome.Ok(next);
    }

    /// <summary>
    /// 选中的预设名（照 Lix <c>load_config_file_config</c> → <c>load_external_preset</c>）：工程里的 <c>*_settings_id</c>
    /// 与系统父预设不同、且工程内嵌了同名预设时为内嵌预设，其 inherits 为父预设名。
    /// 否则工艺、打印机、第 1 槽耗材选中系统父预设（按工程值改过也仍是系统预设名，inherits 为空）；多槽时第 2 槽起（从末槽往前载）按工程值改过的另建外部预设，名为"原名(文件名)"
    /// （已有同名而取值不同时"原名-1(文件名)"……），inherits 为系统预设名；没改过的仍为系统预设名。
    /// </summary>
    /// <paramref name="userSlots"/>：认作本机用户耗材预设的槽与该预设的 inherits：选中的就是这份用户预设，名字不变。
    private static ProjectPresetNames SelectedNames(string path, string fileName, Dictionary<string, ConfigValue> file, string printer, string process, List<string> filaments,
        List<IReadOnlyDictionary<string, string>?> filamentOverrides, HashSet<int> substituted, Dictionary<int, string> userSlots, bool printerSubstituted,
        bool processSubstituted)
    {
        var embedded = new HashSet<(int, string)>();
        foreach (ProjectEmbeddedPreset e in ProjectArchiveFacts.ReadEmbeddedPresets(path))
        {
            embedded.Add((e.Type, e.Name));
        }

        bool IsEmbedded(int type, string named, string parent) => named.Length > 0 && named != parent && embedded.Contains((type, named));

        string processId = Text(file, "print_settings_id");
        string printerId = Text(file, "printer_settings_id");
        bool processEmbedded = IsEmbedded(ProjectArchiveFacts.TypePrint, processId, process);
        bool printerEmbedded = IsEmbedded(ProjectArchiveFacts.TypePrinter, printerId, printer);
        IReadOnlyList<string> ids = Elements(file, "filament_settings_id");
        var names = new string[filaments.Count];
        var inherits = new string[filaments.Count];
        var created = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = filaments.Count - 1; i >= 0; i--)
        {
            string original = i < ids.Count && ids[i].Length > 0 ? ids[i] : filaments[i];
            if (userSlots.TryGetValue(i, out string? userInherits))
            {
                (names[i], inherits[i]) = (filaments[i], userInherits);
                continue;
            }

            if (IsEmbedded(ProjectArchiveFacts.TypeFilament, original, filaments[i]))
            {
                (names[i], inherits[i]) = (original, filaments[i]);
                continue;
            }

            // 换了基础的槽（预设库里没有工程的耗材预设）总是外部预设"原名(文件名)"，与原版找不到系统预设时一样。
            bool external = substituted.Contains(i);
            if (!external && (i == 0 || filamentOverrides[i] is not { Count: > 0 }))
            {
                (names[i], inherits[i]) = (filaments[i], string.Empty);
                continue;
            }

            string values = Fingerprint(filamentOverrides[i] ?? new Dictionary<string, string>());
            for (int idx = 0; ; idx++)
            {
                string candidate = (idx == 0 ? original : original + "-" + idx.ToString(CultureInfo.InvariantCulture)) + "(" + fileName + ")";
                if (!created.TryGetValue(candidate, out string? existing))
                {
                    created[candidate] = values;
                    (names[i], inherits[i]) = (candidate, filaments[i]);
                    break;
                }

                if (existing == values)
                {
                    (names[i], inherits[i]) = (candidate, filaments[i]);
                    break;
                }
            }
        }

        // 换了基础的工艺、打印机（预设库里没有工程的预设）：外部预设"原名(文件名)"，inherits 为所用的内置基础。
        string External(string id, string parent) => (id.Length > 0 ? id : parent) + "(" + fileName + ")";
        (string processName, string processInherits) = processEmbedded ? (processId, process)
            : processSubstituted ? (External(processId, process), process) : (process, string.Empty);
        (string printerName, string printerInherits) = printerEmbedded ? (printerId, printer)
            : printerSubstituted ? (External(printerId, printer), printer) : (printer, string.Empty);
        return new ProjectPresetNames(processName, process, processInherits, names, filaments, inherits, printerName, printer, printerInherits);
    }

    /// <summary>预设库里没有工程的打印机预设时组合用的内置打印机：各厂商（先 Snapmaker）里 <c>printer_model</c>、<c>printer_variant</c>、喷嘴数都与工程相同的第一个可实例化的打印机预设；没有时 null。</summary>
    private static (VendorPresets Vendor, string Name)? FallbackPrinter(PresetLibrary library, Dictionary<string, ConfigValue> file)
    {
        string model = Text(file, "printer_model");
        string variant = Text(file, "printer_variant");
        int nozzles = Elements(file, "nozzle_diameter").Count;
        if (model.Length == 0)
        {
            return null;
        }

        foreach (VendorPresets v in Vendors(library))
        {
            foreach (ResolvedPreset p in v.Tree.Presets)
            {
                if (p.Category == PresetCategory.Machine && p.Instantiable && VendorPresets.RawString(p, "printer_model") == model
                    && VendorPresets.RawString(p, "printer_variant") == variant
                    && (nozzles == 0 || Math.Max(1, VendorPresets.Count(p, "nozzle_diameter")) == nozzles))
                {
                    return (v, p.Name);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 预设库里没有 <paramref name="name"/> 时组合用的内置耗材：依次试去掉 OrcaFilamentLibrary 后缀 " @System" 的名字、"Generic " + 该槽的 <c>filament_type</c>、"Generic PLA"，
    /// 取第一个可实例化的；都没有时为 null。工程值随后全部作为该槽的改动，打印的值不变。
    /// </summary>
    private static (string Name, ResolvedPreset Preset)? FallbackFilament(PresetTree tree, string name, IReadOnlyList<string> types, int slot)
    {
        const string SystemSuffix = " @System";
        var candidates = new List<string>(3);
        if (name.EndsWith(SystemSuffix, StringComparison.Ordinal) && name.Length > SystemSuffix.Length)
        {
            candidates.Add(name[..^SystemSuffix.Length]);
        }

        string type = slot < types.Count ? types[slot] : types.Count == 1 ? types[0] : string.Empty;
        if (type.Length > 0)
        {
            candidates.Add("Generic " + type);
        }

        candidates.Add("Generic PLA");
        foreach (string candidate in candidates)
        {
            if (tree.Find(PresetCategory.Filament, candidate) is { Instantiable: true } found)
            {
                return (found.Name, found);
            }
        }

        return null;
    }

    private static ResolvedPreset? FindUser(IReadOnlyList<ResolvedPreset> users, string name)
    {
        foreach (ResolvedPreset u in users)
        {
            if (u.Category == PresetCategory.Filament && string.Equals(u.Name, name, StringComparison.Ordinal))
            {
                return u;
            }
        }

        return null;
    }

    /// <summary>
    /// 认作本机用户耗材预设 <paramref name="user"/> 的槽相对它的改动（照 2.4.1 load_external_preset）：工程里该槽有 inherits 且父预设 <paramref name="fileParent"/> 在时，
    /// 差异记录（<paramref name="listed"/>）列了的键取工程值、没列的取父预设的值；没有 inherits 时全取工程值。再与 <paramref name="user"/> 的生效值比，不同的键为改动（不比 <see
    /// cref="Identity"/> 与工程级键）。
    /// </summary>
    private static Dictionary<string, string>? UserSlotChanged(Dictionary<string, ConfigValue> file, int slot, int slots, IReadOnlyList<string> selfIndex,
        HashSet<string> listed, ResolvedPreset user, ResolvedPreset? fileParent, ConfigDiagnostics diagnostics, out string? problem)
    {
        Dictionary<string, ConfigValue> mine = PresetCombiner.Loaded(user, PresetCombiner.Filament, diagnostics, withSafetyKeys: true);
        if (fileParent is null)
        {
            var all = new HashSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, ConfigValue> kv in mine)
            {
                all.Add(kv.Key);
            }

            return FilamentChanged(file, slot, slots, selfIndex, all, mine, substitute: true, out problem);
        }

        if (FilamentChanged(file, slot, slots, selfIndex, listed, mine, substitute: false, out problem) is not { } changed)
        {
            return null;
        }

        foreach (KeyValuePair<string, ConfigValue> kv in PresetCombiner.Loaded(fileParent, PresetCombiner.Filament, diagnostics, withSafetyKeys: true))
        {
            if (listed.Contains(kv.Key) || Array.IndexOf(Identity, kv.Key) >= 0 || IsProjectKey(kv.Key) || !mine.TryGetValue(kv.Key, out ConfigValue? own))
            {
                continue;
            }

            if (!ProjectPresetLoad.Same(kv.Key, kv.Value, own))
            {
                if (kv.Value.Shape == ValueShape.Vector && own.Shape == ValueShape.Vector && Elements(kv.Value).Count != Elements(own).Count)
                {
                    problem = "Project filament value \"" + kv.Key + "\" does not match the columns of its preset";
                    return null;
                }

                changed[kv.Key] = PresetSelection.Text(kv.Key, kv.Value);
            }
        }

        return changed;
    }

    /// <summary>覆盖值按键字节序连成一串（比两槽的改动是否相同用）。</summary>
    private static string Fingerprint(IReadOnlyDictionary<string, string> values)
    {
        var keys = new List<string>(values.Count);
        foreach (KeyValuePair<string, string> kv in values)
        {
            keys.Add(kv.Key);
        }

        string[] sorted = [.. keys];
        SlicerNet.Core.Collections.StableSort.Sort(sorted.AsSpan(), StringComparer.Ordinal);
        var sb = new System.Text.StringBuilder();
        foreach (string k in sorted)
        {
            sb.Append(k).Append('\u0001').Append(values[k]).Append('\u0002');
        }

        return sb.ToString();
    }

    /// <summary>
    /// 文件里的工程级键（照 Lix <c>project_config.apply_only(config, s_project_options)</c>），原版序列化文本。冲刷三键（随后由
    /// <c>update_multi_material_filament_presets</c> 按槽数与喷嘴数重排）、<c>curr_bed_type</c>（导入时已按原版纠正）与 <c>filament_map</c>
    /// （<c>full_fff_config</c> 另写）照选择的规则写，不在此列。
    /// </summary>
    private static Dictionary<string, string> FileProjectValues(Dictionary<string, ConfigValue> file)
    {
        var out_ = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string key in LixDefaults.ProjectOptionKeys)
        {
            if (key is "flush_volumes_matrix" or "flush_volumes_vector" or "flush_multiplier" or "curr_bed_type" or "filament_map")
            {
                continue;
            }

            if (file.TryGetValue(key, out ConfigValue? v))
            {
                out_[key] = PresetSelection.Text(key, v);
            }
        }

        return out_;
    }

    /// <summary>U1-TCO 开关：文件里有且读得出的取文件值，其余取 <paramref name="defaults"/>（本机默认）；两边都没有时为 null（组合取 Core 缺省）。</summary>
    private static Dictionary<string, string>? SwitchValues(Dictionary<string, ConfigValue> file, IReadOnlyDictionary<string, string>? defaults)
    {
        Dictionary<string, string>? values = null;
        foreach (U1tcoSwitches.Switch sw in U1tcoSwitches.All)
        {
            string? text = file.TryGetValue(sw.Key, out ConfigValue? v) ? U1tcoSwitches.Canonical(sw.Key, PresetSelection.Text(sw.Key, v)) : null;
            text ??= defaults is not null && defaults.TryGetValue(sw.Key, out string? d) ? d : null;
            if (text is not null)
            {
                (values ??= new Dictionary<string, string>(StringComparer.Ordinal))[sw.Key] = text;
            }
        }

        return values;
    }

    internal static bool HasProjectSettings(string path)
    {
        using var zip = System.IO.Compression.ZipFile.OpenRead(path);
        foreach (System.IO.Compression.ZipArchiveEntry entry in zip.Entries)
        {
            if (string.Equals(entry.FullName, Mdl.ThreeMf.Write.ProjectFileParts.ProjectSettingsEntry, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>预设类型的键中与系统预设取值不同的（原版写出的单值也按各项相同比），值为原版序列化文本。<paramref name="preset"/> 给出时，文件差异记录列了（<paramref
    /// name="listed"/>）、预设链没写而取原版缺省、且缺省字面量为 float 的键按 double(float) 比（原版缺省存 double(float(x))，文件 0.01 与缺省 0.01f 不同）。</summary>
    private static Dictionary<string, string> Changed(Dictionary<string, ConfigValue> edited, Dictionary<string, ConfigValue> system, ResolvedPreset? preset = null,
        HashSet<string>? listed = null)
    {
        var out_ = new Dictionary<string, string>(StringComparer.Ordinal);
        var own = new HashSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, ConfigValue> kv in preset?.Document.Entries ?? [])
        {
            own.Add(kv.Key);
        }

        foreach (KeyValuePair<string, ConfigValue> kv in system)
        {
            if (Array.IndexOf(Identity, kv.Key) >= 0 || IsProjectKey(kv.Key) || !edited.TryGetValue(kv.Key, out ConfigValue? v))
            {
                continue;
            }

            if (preset is not null && listed is not null && listed.Contains(kv.Key) && !own.Contains(kv.Key) && LixDefaults.TryGet(kv.Key, out LixDefaults.Entry e) && e.FloatLiteral && !e.Nullable)
            {
                if (!PresetSelection.SameItems(PresetSelection.CanonicalItems(kv.Key, Expanded(v, Elements(kv.Value).Count)), PresetSelection.CanonicalItems(kv.Key, kv.Value), floatDefault: true))
                {
                    out_[kv.Key] = PresetSelection.Text(kv.Key, v);
                }

                continue;
            }

            if (!ProjectPresetLoad.Same(kv.Key, v, kv.Value) && !ProjectPresetLoad.Same(kv.Key, v, PresetCombiner.Written(kv.Key, kv.Value))
                && !ProjectPresetLoad.Same(kv.Key, Expanded(v, Elements(kv.Value).Count), kv.Value))
            {
                out_[kv.Key] = PresetSelection.Text(kv.Key, v);
            }
        }

        return out_;
    }

    /// <summary>第 <paramref name="slot"/> 槽耗材改过的键：按变体分列的键取 <c>filament_self_index</c> 为该槽的列，每耗材一项的取第 slot
    /// 项，单值（原版各项相同写一个值）用于每槽；与系统预设列数不符且不是单值时为 null（<paramref name="problem"/>）。</summary>
    private static Dictionary<string, string>? FilamentChanged(Dictionary<string, ConfigValue> file, int slot, int slots, IReadOnlyList<string> selfIndex,
        HashSet<string> changedKeys, Dictionary<string, ConfigValue> system, bool substitute, out string? problem)
    {
        problem = null;
        var out_ = new Dictionary<string, string>(StringComparer.Ordinal);
        string own = (slot + 1).ToString(CultureInfo.InvariantCulture);
        foreach (KeyValuePair<string, ConfigValue> kv in system)
        {
            if (Array.IndexOf(Identity, kv.Key) >= 0 || IsProjectKey(kv.Key) || !changedKeys.Contains(kv.Key) || !file.TryGetValue(kv.Key, out ConfigValue? v))
            {
                continue;
            }

            ConfigValue mine;
            IReadOnlyList<string> el = Elements(v);
            if (kv.Value.Shape != ValueShape.Vector)
            {
                mine = v.Shape == ValueShape.Vector ? ConfigValue.Scalar(el.Count > 0 ? el[0] : string.Empty) : v;
            }
            else if (v.Shape != ValueShape.Vector || el.Count == 1)
            {
                mine = Expanded(v, Elements(kv.Value).Count);
            }
            else if (selfIndex.Count == el.Count && ((LixDefaults.TryGet(kv.Key, out LixDefaults.Entry e) && e.Load.Variant == "filament") || selfIndex.Count > slots))
            {
                // 较新版本按变体分列的键不一定在本引擎的变体键表里（OrcaSlicer 2.5 的 nozzle_temperature_range_high 等）：项数等于逐列 filament_self_index 且多于槽数时同样按列取。
                var block = new List<string>();
                for (int c = 0; c < el.Count; c++)
                {
                    if (selfIndex[c] == own)
                    {
                        block.Add(el[c]);
                    }
                }

                if (block.Count != Elements(kv.Value).Count && ByVariant(file, selfIndex, own, block, system) is { } picked)
                {
                    block = picked;
                }

                mine = ConfigValue.Vector(block);
            }
            else if (el.Count == slots)
            {
                mine = Expanded(ConfigValue.Vector([el[slot]]), Elements(kv.Value).Count);
            }
            else
            {
                problem = "Project filament value \"" + kv.Key + "\" has " + el.Count.ToString(CultureInfo.InvariantCulture) + " items for "
                    + slots.ToString(CultureInfo.InvariantCulture) + " filaments";
                return null;
            }

            if (ProjectPresetLoad.Same(kv.Key, mine, kv.Value) || SameUniform(kv.Key, mine, kv.Value))
            {
                continue;
            }

            if (kv.Value.Shape == ValueShape.Vector && Elements(mine).Count != Elements(kv.Value).Count && substitute && Uniform(Elements(mine)))
            {
                // 换了基础的槽：工程按自己的变体列写的单一取值铺到所选内置预设的列数（各列同值，打印值不变）。
                mine = Expanded(ConfigValue.Vector([Elements(mine)[0]]), Elements(kv.Value).Count);
            }

            if (kv.Value.Shape == ValueShape.Vector && Elements(mine).Count != Elements(kv.Value).Count)
            {
                problem = "Project filament value \"" + kv.Key + "\" does not match the columns of its preset";
                return null;
            }

            out_[kv.Key] = PresetSelection.Text(kv.Key, mine);
        }

        return out_;
    }

    /// <summary>
    /// 该槽在工程里的变体列与所选预设的列不一一对应时（OrcaSlicer 2.5 写的 "Generic PLA Matte @System" 每耗材 6 个变体列，内置预设 1–2 列），按变体名取列：所选预设的每一列
    /// 取工程里同名变体的值，找不到同名时取该耗材的第一列〔OrcaSlicer 2.5.2 <c>PrintConfig.cpp</c>
    /// <c>update_values_to_printer_extruders_for_multiple_filaments</c>：按头的挤出机类型与喷嘴流量类型找变体列，找不到时用该耗材的第一个变体〕。预设没写变体名时按原版缺省
    /// "Direct Drive Standard"。工程没有逐列变体名、或列数对不上时为 null（照旧报列数不符）。
    /// </summary>
    private static List<string>? ByVariant(Dictionary<string, ConfigValue> file, IReadOnlyList<string> selfIndex, string own, List<string> block,
        Dictionary<string, ConfigValue> system)
    {
        IReadOnlyList<string> fileVariants = Elements(file, ConfigTables.FilamentExtruderVariant);
        if (fileVariants.Count != selfIndex.Count || block.Count == 0)
        {
            return null;
        }

        var names = new List<string>();
        for (int c = 0; c < selfIndex.Count; c++)
        {
            if (selfIndex[c] == own)
            {
                names.Add(fileVariants[c]);
            }
        }

        if (names.Count != block.Count)
        {
            return null;
        }

        IReadOnlyList<string> wanted = system.TryGetValue(ConfigTables.FilamentExtruderVariant, out ConfigValue? sv) ? Elements(sv) : [];
        if (wanted.Count == 0)
        {
            wanted = [DefaultVariant];
        }

        var picked = new List<string>(wanted.Count);
        foreach (string w in wanted)
        {
            int at = names.IndexOf(w);
            picked.Add(block[at >= 0 ? at : 0]);
        }

        return picked;
    }

    private const string DefaultVariant = "Direct Drive Standard";

    private static bool Uniform(IReadOnlyList<string> items)
    {
        if (items.Count == 0)
        {
            return false;
        }

        foreach (string s in items)
        {
            if (s != items[0])
            {
                return false;
            }
        }

        return true;
    }

    private static readonly HashSet<string> ProjectKeys = new(LixDefaults.ProjectOptionKeys, StringComparer.Ordinal);

    private static bool IsProjectKey(string key) => ProjectKeys.Contains(key);

    /// <summary>两边各项都相同、且取值相同（列数不同也算相同：原版的列补齐只是重复同一个值）。</summary>
    private static bool SameUniform(string key, ConfigValue a, ConfigValue b)
    {
        IReadOnlyList<string> x = Elements(a);
        IReadOnlyList<string> y = Elements(b);
        if (x.Count == 0 || y.Count == 0)
        {
            return false;
        }

        foreach (string s in x)
        {
            if (s != x[0])
            {
                return false;
            }
        }

        foreach (string s in y)
        {
            if (s != y[0])
            {
                return false;
            }
        }

        return ProjectPresetLoad.Same(key, ConfigValue.Vector([x[0]]), ConfigValue.Vector([y[0]]));
    }

    private static ConfigValue Expanded(ConfigValue v, int n)
    {
        IReadOnlyList<string> el = Elements(v);
        if (el.Count != 1 || n <= 1)
        {
            return v.Shape == ValueShape.Vector ? v : ConfigValue.Vector(el);
        }

        var items = new List<string>(n);
        for (int i = 0; i < n; i++)
        {
            items.Add(el[0]);
        }

        return ConfigValue.Vector(items);
    }

    /// <summary>含 <paramref name="printer"/> 的厂商预设：先 Snapmaker，再按字节序试预设目录下的其他厂商。</summary>
    private static VendorPresets? FindVendor(PresetLibrary library, string printer)
    {
        foreach (VendorPresets v in Vendors(library))
        {
            if (v.Tree.Find(PresetCategory.Machine, printer) is { Instantiable: true })
            {
                return v;
            }
        }

        return null;
    }

    /// <summary>预设目录下能读的厂商：先 Snapmaker，再按字节序其他厂商（读不了的跳过）。</summary>
    internal static IEnumerable<VendorPresets> Vendors(PresetLibrary library)
    {
        var names = new List<string> { "Snapmaker" };
        try
        {
            var others = new List<string>();
            foreach (string f in Directory.EnumerateFiles(library.ProfilesRoot, "*.json"))
            {
                string stem = Path.GetFileNameWithoutExtension(f);
                if (stem != "Snapmaker")
                {
                    others.Add(stem);
                }
            }

            SlicerNet.Core.Collections.StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(others), StringComparer.Ordinal);
            names.AddRange(others);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        foreach (string name in names)
        {
            VendorPresets v;
            try
            {
                v = library.Vendor(name);
            }
            catch (PresetLibraryException)
            {
                continue;
            }

            yield return v;
        }
    }

    /// <summary>各头喷嘴直径的微米数（原版 lround）。</summary>
    private static List<int> Microns(Dictionary<string, ConfigValue> config)
    {
        var out_ = new List<int>();
        foreach (string s in Elements(config, "nozzle_diameter"))
        {
            out_.Add(double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double mm) && mm > 0 ? (int)Math.Floor((mm * 1000) + 0.5) : 0);
        }

        return out_;
    }

    /// <summary>盘层映射键改长时的补值：filament_map 补 1，filament_nozzle_map 补 0，filament_volume_map 补 Standard（0）。</summary>
    private static readonly (string Key, string Fill)[] PlateMapFills = [("filament_map", "1"), ("filament_nozzle_map", "0"), ("filament_volume_map", "0")];

    private static ImmutableArray<DocumentPlate> ResizePlateMaps(ImmutableArray<DocumentPlate> plates, int slots)
    {
        ImmutableArray<DocumentPlate>.Builder b = ImmutableArray.CreateBuilder<DocumentPlate>(plates.Length);
        foreach (DocumentPlate plate in plates)
        {
            ImmutableSortedDictionary<string, string> config = plate.Config;
            foreach ((string key, string fill) in PlateMapFills)
            {
                if (config.TryGetValue(key, out string? text) && NativeOptionCodec.TryGetItems(key, text, out string[] items) && items.Length != slots)
                {
                    var resized = new string[slots];
                    for (int i = 0; i < slots; i++)
                    {
                        resized[i] = i < items.Length ? items[i] : fill;
                    }

                    config = config.SetItem(key, NativeOptionCodec.BuildVector(key, resized));
                }
            }

            b.Add(ReferenceEquals(config, plate.Config) ? plate : plate with { Config = config });
        }

        return b.MoveToImmutable();
    }

    internal static List<int>? Ints(Dictionary<string, string> map, string key, int n)
    {
        if (!map.TryGetValue(key, out string? text) || !NativeOptionCodec.TryGetItems(key, text, out string[] items) || items.Length != n)
        {
            return null;
        }

        var out_ = new List<int>(n);
        foreach (string s in items)
        {
            if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            {
                return null;
            }

            out_.Add(v);
        }

        return out_;
    }

    internal static string RequestJson(PresetSelectionRequest request)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("source", "project");
            w.WriteString("vendor", request.Vendor);
            w.WriteString("printer", request.Printer);
            w.WriteString("process", request.Process);
            w.WriteStartArray("filaments");
            foreach (string f in request.Filaments)
            {
                w.WriteStringValue(f);
            }

            w.WriteEndArray();
            w.WriteBoolean("processFollowsNozzle", request.ProcessFollowsNozzle);
            w.WriteBoolean("nozzleFilamentEnabled", request.NozzleFilamentEnabled);
            w.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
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

    private static IReadOnlyList<string> Elements(ConfigValue v) => v.Shape == ValueShape.Vector ? v.Elements : [v.Text];

    private static IReadOnlyList<string> Elements(Dictionary<string, ConfigValue> d, string key) => d.TryGetValue(key, out ConfigValue? v) ? Elements(v) : [];

    private static string Text(Dictionary<string, ConfigValue> d, string key) => d.TryGetValue(key, out ConfigValue? v) ? v.Text : string.Empty;
}
