using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Config;
using SlicerNet.Core.Macro;

namespace SlicerNet.Core.Session;

/// <summary>A <c>select-presets</c> request。可选项未给为 null。</summary>
public sealed record PresetSelectionRequest(
    string Vendor,
    string Printer,
    string Process,
    IReadOnlyList<string> Filaments,
    IReadOnlyList<int>? FilamentMaps,
    IReadOnlyList<int>? FilamentVolumeMaps,
    bool ProcessFollowsNozzle,
    bool NozzleFilamentEnabled,
    IReadOnlyDictionary<string, string>? PrinterOverrides,
    IReadOnlyDictionary<string, string>? ProcessOverrides,
    IReadOnlyDictionary<string, string>? ProjectOverrides,
    IReadOnlyList<int>? FilamentSlotOrigins,
    string? UserPresetDirectory)
{
    /// <summary>各槽耗材的覆盖值（原版序列化文本），只由读工程时的逐头组合设（工程里改过的耗材键）；null 或某槽 null 时不改。</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string>?>? FilamentOverrides { get; init; }

    /// <summary>读工程时的组合：在编工艺可以是按头设值的宽布局（工程里的头值）。</summary>
    internal bool FromProject { get; init; }

    /// <summary>
    /// 读工程时选中的预设名（工程内嵌预设，原版 <c>load_project_embedded_presets</c> 后 <c>load_external_preset</c> 按原名选中）：组合结果的<c>*_settings_id</c> 与 <c>
    /// inherits_group</c>、每头工艺来源的预设名照它写；null 时照系统预设写。
    /// </summary>
    internal ProjectPresetNames? ProjectNames { get; init; }

    /// <summary>
    /// 读工程时文件里的工程级键（原版 <c>project_config.apply_only(config, s_project_options)</c>，原版序列化文本）：组合后照文件值写，再对齐耗材颜色列
    /// （<c>EnsureFilamentColorFieldsAligned</c>）；null 时照选择的规则写。
    /// </summary>
    internal IReadOnlyDictionary<string, string>? ProjectFileValues { get; init; }

    /// <summary>
    /// U1-TCO 开关的本机默认（select-presets / project-open 的 <c>switchDefaults</c>）：会话配置里还没有某开关时组合取这里的值；读工程时为文件值叠在本机默认上。null 或缺某键时取 Core 缺省。
    /// </summary>
    public IReadOnlyDictionary<string, string>? SwitchDefaults { get; init; }

    /// <summary>工程换打印机：按喷嘴换耗材时对这些槽保留原预设（原版 <c>keep_edited</c>：转移改动的槽，reason DirtyKept）；null 时不保留。</summary>
    internal Func<int, bool>? NozzleKeep { get; init; }

    /// <summary>工程换打印机的预览：非 null 时按喷嘴换耗材的各槽目标追加到这里（保留的槽记为 DirtyKept）。</summary>
    internal List<NozzleFilamentTarget>? NozzleReport { get; init; }
}

/// <summary>
/// 读工程时选中的预设名：<paramref name="Process"/> / <paramref name="Printer"/> / <paramref name="Filaments"/> 为选中的名（内嵌预设名或系统预设名），<c>*
/// Parent</c> 为组合用的系统预设名，<c>*Inherits</c> 为选中预设的 inherits（系统预设为空）。
/// </summary>
internal sealed record ProjectPresetNames(
    string Process,
    string ProcessParent,
    string ProcessInherits,
    IReadOnlyList<string> Filaments,
    IReadOnlyList<string> FilamentParents,
    IReadOnlyList<string> FilamentInherits,
    string Printer,
    string PrinterParent,
    string PrinterInherits);

/// <summary>
/// 预设选择：按"厂商 + 打印机 + 工艺 + 各槽耗材 + 映射 + 覆盖值"重新组合会话配置，记下选择元数据（<c>selection</c> 读回）。步骤与原版选择相同：补齐槽、按来源槽重排工程数组、覆盖值、热床、数组对齐、映射、兼容检查、组合（
/// <see cref="PresetCombiner.CombineForPrint"/>）、变色槽冲刷量、整体校验；换机型时清各盘耗材映射。任何一步失败会话不变。逐头不同喷嘴 / 非 Standard 流量 / 逐头工艺的组合（原版
/// PerHeadProcess）尚未实现，回 Unsupported（已知缺口）。
/// </summary>
public static class PresetSelection
{
    public const int MaximumFilaments = 64;

    private const string DefaultColour = "#26A69A";

    /// <summary>每槽的工程数组（原版 per_filament_project_keys）。</summary>
    private static readonly string[] PerFilamentProjectKeys = ["filament_colour", "filament_multi_colors", "filament_colour_type", "filament_multi_colour", "filament_nozzle_map"];

    /// <summary>换机型时从各盘配置删掉的耗材映射键。</summary>
    private static readonly string[] PlateMapKeys = ["filament_map_mode", "filament_map", "filament_volume_map", "filament_nozzle_map", "filament_maps"];

    /// <summary>热床类型的枚举名，按原版 BedType 的取值（0 = Default Plate）。</summary>
    private static readonly string[] BedTypes = ["Default Plate", "Cool Plate", "Engineering Plate", "High Temp Plate", "Textured PEI Plate", "Textured Cool Plate", "Graphic Effect Plate", "Supertack Plate"];

    private static readonly string[] IgnoredDiffKeys = ["inherits", "print_settings_id", "filament_settings_id", "printer_settings_id"];

    /// <summary>
    /// 在 <paramref name="current"/> 上做一次选择。成功时 <see cref="SessionOutcome.State"/> 为提交用的新状态（调用方 CAS 提交）。
    /// <paramref name="flushDataDir"/> 为 <c>&lt;resources&gt;/flush</c>（变色槽重算冲刷量用），可为 null。
    /// </summary>
    public static SessionOutcome Select(DocumentState current, PresetSelectionRequest request, string requestJson, VendorPresets vendor, string? flushDataDir)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(requestJson);
        ArgumentNullException.ThrowIfNull(vendor);
        try
        {
            return SelectCore(current, request, requestJson, vendor, flushDataDir, null);
        }
        catch (PerHeadCompositionException e)
        {
            return SessionOutcome.Fail("Unsupported", e.Message);
        }
        catch (IOException e)
        {
            return SessionOutcome.Fail("ConfigurationInvalid", e.Message);
        }
    }

    /// <summary>
    /// 按会话的选择重组一次工艺（工程保存用）：同一请求、同一批预设（<see cref="PresetSelectionSources"/>，用户工艺取记下的那份，不重读目录），工程层取选择时的基础层，工艺覆盖值另加
    /// <paramref name="processEdits"/>（在编工艺上的共享改动）；只做到组合，不重算冲刷量、不校验。返回组合出的配置（逐头组合时为每 (头 × 流量) 一列）；选择失败时 null，
    /// <paramref name="problem"/> 为原因。
    /// </summary>
    internal static Dictionary<string, ConfigValue>? Recompose(DocumentState state, IReadOnlyDictionary<string, string> processEdits, VendorPresets vendor, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(processEdits);
        ArgumentNullException.ThrowIfNull(vendor);
        problem = null;
        if (state.Presets is not { Sources: { } src } presets)
        {
            problem = "No preset selection";
            return null;
        }

        var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in src.Request.ProcessOverrides ?? new Dictionary<string, string>())
        {
            overrides[kv.Key] = kv.Value;
        }

        foreach (KeyValuePair<string, string> kv in processEdits)
        {
            overrides[kv.Key] = kv.Value;
        }

        // 用户打印机 / 耗材预设用选择时叠进来的那份（含原请求与按喷嘴换耗材可能用到的），与工程保存的基础同一版本，不再读目录。
        var holder = new RecomposeHolder(src.UserProcess, src.ChosenUserProcesses, src.UserOverlay);
        vendor = vendor.With(src.UserOverlay);
        PresetSelectionRequest request = src.Request with { ProcessOverrides = overrides, FilamentSlotOrigins = null };
        SessionOutcome outcome;
        try
        {
            outcome = SelectCore(state with { Config = presets.BaseLayer }, request, presets.RequestJson, vendor, null, holder);
        }
        catch (Exception e) when (e is PerHeadCompositionException or IOException)
        {
            problem = e.Message;
            return null;
        }

        if (!outcome.Succeeded || holder.Composed is null)
        {
            problem = outcome.Message ?? "Selection cannot be composed again";
            return null;
        }

        return holder.Composed;
    }

    private sealed class RecomposeHolder(UserPreset? user, IReadOnlyList<UserPreset> chosen, IReadOnlyList<ResolvedPreset> overlay)
    {
        public UserPreset? User { get; } = user;

        public IReadOnlyList<ResolvedPreset> Overlay { get; } = overlay;

        public IReadOnlyList<UserPreset> Chosen { get; } = chosen;

        public Dictionary<string, ConfigValue>? Composed { get; set; }
    }

    private static SessionOutcome SelectCore(DocumentState current, PresetSelectionRequest request, string requestJson, VendorPresets vendor, string? flushDataDir, RecomposeHolder? recompose)
    {
        // 用户打印机与耗材预设（创建打印机建的独立预设与其克隆耗材）：叠进本次选择用的厂商预设，按名字照常查找、判兼容。重组时不重读目录：Recompose 已把记下的打印机与耗材预设叠进来。
        IReadOnlyList<ResolvedPreset> userOverlay = recompose?.Overlay ?? [];
        if (recompose is null && request.UserPresetDirectory is { } userDir && Path.IsPathFullyQualified(userDir))
        {
            var unmapped = new HashSet<(PresetCategory Category, string Name)>();
            userOverlay = vendor.UserPresetOverlay(userDir, unmapped);
            vendor = vendor.With(userOverlay);

            // 系统预设（含 renamed_from 旧名）能解析的名字不算：系统优先，被遮住的用户预设不参与。
            bool Blocked(PresetCategory category, string name) => unmapped.Contains((category, name)) && vendor.Tree.Find(category, name) is null;
            bool blocked = Blocked(PresetCategory.Machine, request.Printer);
            foreach (string f in request.Filaments)
            {
                blocked |= Blocked(PresetCategory.Filament, f);
            }

            if (blocked)
            {
                // 需按变体列对位的用户打印机 / 耗材：同用户工艺预设（下面），未做，不按位置硬用。
                return SessionOutcome.Fail("Unsupported", "This user printer or filament preset needs per-variant column mapping, which SliceCore does not do yet.");
            }
        }

        // 用户工艺预设（只读；读不进的文件跳过，结果是"工艺不存在"，同原版）。重组时用记下的那份。
        UserPreset? userProcess = recompose?.User;
        if (recompose is null && request.UserPresetDirectory is { } dir)
        {
            if (!Path.IsPathFullyQualified(dir))
            {
                return Fail("userPresetDirectory must be an absolute directory path");
            }

            foreach (UserPreset u in UserPresets.Load(vendor, dir).Processes)
            {
                if (string.Equals(u.Preset.Name, request.Process, StringComparison.Ordinal))
                {
                    userProcess = u;
                }
            }
        }

        List<string> filaments = [.. request.Filaments];
        if (filaments.Count is 0 or > MaximumFilaments)
        {
            return Fail("Invalid filament slot count");
        }

        if (vendor.Tree.Find(PresetCategory.Machine, request.Printer) is not { Instantiable: true } printer)
        {
            return Fail("Printer preset does not exist");
        }

        ResolvedPreset? process = userProcess?.Preset ?? (vendor.Tree.Find(PresetCategory.Process, request.Process) is { Instantiable: true } p ? p : null);
        if (process is null)
        {
            return Fail("Process preset does not exist");
        }

        if (userProcess is { NeedsColumnMapping: true })
        {
            return SessionOutcome.Fail("Unsupported", "This user process preset needs per-head column mapping, which SliceCore does not do yet.");
        }

        foreach (string name in filaments)
        {
            if (vendor.Tree.Find(PresetCategory.Filament, name) is not { Instantiable: true })
            {
                return Fail("Filament preset does not exist");
            }
        }

        // 1 补齐：槽数少于喷头数时用最后一个耗材补齐（映射与来源槽按补齐前的槽数查）。
        var diagnostics = new ConfigDiagnostics();
        Dictionary<string, ConfigValue> printerConfig = PresetCombiner.Loaded(printer, PresetCombiner.Printer, diagnostics, withSafetyKeys: true);
        int heads = Math.Max(1, Elements(printerConfig, "nozzle_diameter").Count);
        int requested = filaments.Count;
        while (filaments.Count < heads)
        {
            filaments.Add(filaments[^1]);
        }

        // 工程层：取会话配置的工程选项（原版 project_config.apply_only(ctx.config)）。
        Dictionary<string, string> before = Map(current.Config);
        var project = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
        foreach (string key in LixDefaults.ProjectOptionKeys)
        {
            if (before.TryGetValue(key, out string? text) && Parse(key, text) is { } v)
            {
                project[key] = v;
            }
            else if (LixDefaults.DefaultValue(key) is { } d)
            {
                // 会话配置没有的工程选项（filament_colour_type、filament_multi_colour 等不在 FullPrintConfig 的键）保留定义缺省：原版新建的 PresetBundle 工程层带全部
                // s_project_options 的缺省，apply_only 只覆盖会话有的键，随后按槽数补长（"1;1;1;1"、";;;"）。
                project[key] = d;
            }
        }

        int oldCount = Math.Max(1, Items(before, "filament_diameter").Length);
        string[] oldColours = Items(before, "filament_colour");
        // 打开工程（FromProject）照原版 update_multi_material_filament_presets 只看总长（槽数² × 喷头数，AlignProjectArrays），不按冲刷倍数的项数清空：2.4 格式工程的冲刷倍数是标量、矩阵按
        // 4 头存，原版原样保留。
        if (!request.FromProject && project.TryGetValue("flush_volumes_matrix", out ConfigValue? oldMatrix))
        {
            int multipliers = Math.Max(1, project.TryGetValue("flush_multiplier", out ConfigValue? m) ? m.Elements.Count : 1);
            if (oldMatrix.Elements.Count != oldCount * oldCount * multipliers)
            {
                project["flush_volumes_matrix"] = ConfigValue.Vector([]);
            }
        }

        // 3 来源槽。
        var origins = new List<int>();
        if (request.FilamentSlotOrigins is { } given)
        {
            if (given.Count != requested)
            {
                return Fail("filamentSlotOrigins must have one entry per filament slot");
            }

            var used = new bool[oldCount];
            foreach (int o in given)
            {
                if (o < -1 || o >= oldCount || (o >= 0 && used[o]))
                {
                    return Fail("filamentSlotOrigins entry outside -1.." + (oldCount - 1).ToString(CultureInfo.InvariantCulture) + " or repeated");
                }

                if (o >= 0)
                {
                    used[o] = true;
                }
            }

            origins.AddRange(given);
            while (origins.Count < filaments.Count)
            {
                origins.Add(-1);
            }
        }
        else
        {
            for (int i = 0; i < filaments.Count; i++)
            {
                origins.Add(i < requested && i < oldCount ? i : -1);
            }
        }

        if (before.TryGetValue("mixed_filament_definitions", out string? defs) && defs.Length > 0)
        {
            if (origins.Count != 4)
            {
                return Fail("U1 mixed recipes require four fixed physical slots");
            }

            for (int i = 0; i < origins.Count; i++)
            {
                if (origins[i] != i)
                {
                    return SessionOutcome.Fail("Unsupported", "Remapping physical sources while mixed recipes exist is unsupported; keep physical source order");
                }
            }
        }

        RemapProjectArrays(project, origins, oldCount, filaments, vendor);

        // 4 覆盖值。
        Dictionary<string, ConfigValue>? printerOverrides = null;
        if (request.PrinterOverrides is { } po)
        {
            if (Overrides(po, printerConfig, out string? bad) is not { } parsed)
            {
                return Fail(bad!);
            }

            printerOverrides = parsed;
            foreach (KeyValuePair<string, ConfigValue> kv in parsed)
            {
                printerConfig[kv.Key] = kv.Value;
            }

            if (Elements(printerConfig, "nozzle_diameter").Count != heads)
            {
                return Fail("Printer override cannot change physical tool count");
            }
        }

        // 用户工艺预设的头值：尺寸戳与当前喷嘴不同的头不用（Lix head_values → Inactive，drop_inactive）；读工程时已在打开时去掉。
        if (userProcess is not null && !request.FromProject)
        {
            var own = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, ConfigValue> kv in process.Document.Entries)
            {
                own[kv.Key] = kv.Value;
            }

            var microns = new List<int>();
            foreach (string d in Elements(printerConfig, "nozzle_diameter"))
            {
                microns.Add(double.TryParse(d, NumberStyles.Float, CultureInfo.InvariantCulture, out double mm) && mm > 0 ? (int)Math.Floor((mm * 1000) + 0.5) : 0);
            }

            if (PerHeadNormalise.DropInactive(own, microns))
            {
                ConfigDocument.Builder dropped = ConfigDocument.CreateBuilder();
                foreach (KeyValuePair<string, ConfigValue> kv in own)
                {
                    dropped.Set(kv.Key, kv.Value);
                }

                foreach (KeyValuePair<string, ConfigValue> kv in process.Document.MetaEntries)
                {
                    dropped.SetMeta(kv.Key, kv.Value);
                }

                process = new ResolvedPreset(process.Category, process.Name, process.Instantiable, dropped.Build(), process.Chain, process.UnsupportedReasons);
            }
        }

        Dictionary<string, ConfigValue>? processOverrides = null;
        if (request.ProcessOverrides is { } pro)
        {
            if (Overrides(pro, PresetCombiner.Loaded(process, PresetCombiner.Print, diagnostics, withSafetyKeys: true), out string? bad) is not { } parsed)
            {
                return Fail(bad!);
            }

            processOverrides = parsed;
        }

        // U1-TCO 开关是工程级参数，不在 s_project_options 里：从工程覆盖里分出来，组合后另写。
        Dictionary<string, string>? switchOverrides = null;
        IReadOnlyDictionary<string, string>? projectOverrides = request.ProjectOverrides;
        if (projectOverrides is not null)
        {
            var rest = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> kv in projectOverrides)
            {
                if (U1tcoSwitches.IsSwitch(kv.Key))
                {
                    (switchOverrides ??= new Dictionary<string, string>(StringComparer.Ordinal))[kv.Key] = kv.Value;
                }
                else
                {
                    rest[kv.Key] = kv.Value;
                }
            }

            projectOverrides = rest;
        }

        if (projectOverrides is { } pjo)
        {
            var projectKeys = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
            foreach (string key in LixDefaults.ProjectOptionKeys)
            {
                projectKeys[key] = project.TryGetValue(key, out ConfigValue? v) ? v : LixDefaults.DefaultValue(key) ?? ConfigValue.Scalar(string.Empty);
            }

            if (Overrides(pjo, projectKeys, out string? bad) is not { } parsed)
            {
                return Fail(bad!);
            }

            foreach (KeyValuePair<string, ConfigValue> kv in parsed)
            {
                project[kv.Key] = kv.Value;
            }
        }

        // 热床：换了打印机（或第一次选择）且没指定时用打印机的缺省板；不在该机所列板型中的改为缺省板或第一种。
        string? previous = PreviousPrinter(current);
        string defaultPlate = DefaultPlate(printerConfig, vendor);
        if (!string.Equals(previous, request.Printer, StringComparison.Ordinal) && request.ProjectOverrides?.ContainsKey("curr_bed_type") != true)
        {
            project["curr_bed_type"] = ConfigValue.Scalar(defaultPlate);
        }

        CorrectBedType(project, printerConfig, defaultPlate);

        // Default tower position: the GUI of the original puts the tower at x 13, y half the bed depth for a new project and, after a
        // machine change, for plates without objects [Snapmaker-Orca v2.4.1 PartPlate.cpp]; the option default (15, 220) is what a CLI
        // run keeps. Here: printer changed (or first selection), no objects, position not given by the request. I3 printers (x 0) are not
        // distinguished: the U1 is not one.
        if (!request.FromProject && current.Objects.IsEmpty && !string.Equals(previous, request.Printer, StringComparison.Ordinal)
            && request.ProjectOverrides?.ContainsKey("wipe_tower_x") != true && request.ProjectOverrides?.ContainsKey("wipe_tower_y") != true
            && BedDepth(printerConfig) is { } bedDepth)
        {
            int towerPlates = Math.Max(1, project.TryGetValue("wipe_tower_x", out ConfigValue? oldX) ? Elements(oldX).Count : 1);
            Span<byte> buf = stackalloc byte[SlicerNet.Core.Numerics.NumberFormatter.MaxExactLength];
            int n = SlicerNet.Core.Numerics.NumberFormatter.FormatDoubleExact(bedDepth * 0.5, 3, buf, new SlicerNet.Core.Numerics.NumberFormatOptions(trimTrailingZeros: true));
            string y = System.Text.Encoding.ASCII.GetString(buf[..n]);
            var xs = new string[towerPlates];
            var ys = new string[towerPlates];
            for (int i = 0; i < towerPlates; i++)
            {
                xs[i] = "13";
                ys[i] = y;
            }

            project["wipe_tower_x"] = ConfigValue.Vector(xs);
            project["wipe_tower_y"] = ConfigValue.Vector(ys);
        }

        // 换打印机（或第一次选择）：上一台机器的喷嘴与换料状态不带到新机器。
        if (!request.FromProject && !string.Equals(previous, request.Printer, StringComparison.Ordinal))
        {
            ResetForPrinterChange(project, printerConfig, request.ProjectOverrides);
        }

        // 6 工程数组对齐槽数与头数。
        AlignProjectArrays(project, filaments, heads, vendor);

        // 7 映射。
        List<int> maps = request.FilamentMaps is { } fm ? [.. fm] : Repeat(1, requested);
        List<int> volumes = request.FilamentVolumeMaps is { } fv ? [.. fv] : Repeat(0, requested);
        if (maps.Count != requested || volumes.Count != requested)
        {
            return Fail("Mapping counts must equal filament slot count");
        }

        while (maps.Count < filaments.Count)
        {
            maps.Add(1);
            volumes.Add(0);
        }

        for (int i = 0; i < maps.Count; i++)
        {
            if (maps[i] < 1 || maps[i] > heads || volumes[i] < 0 || PresetCombiner.VolumeTypeName(volumes[i]) is null)
            {
                return Fail("Filament tool or volume mapping outside native range");
            }
        }

        project["filament_map"] = ConfigValue.Vector(Texts(maps));
        project["filament_volume_map"] = ConfigValue.Vector(Texts(volumes));
        var physical = new List<string>(project.TryGetValue("nozzle_volume_type", out ConfigValue? nvt) ? nvt.Elements : []);
        if (physical.Count > heads)
        {
            physical.RemoveRange(heads, physical.Count - heads);
        }

        while (physical.Count < heads)
        {
            physical.Add("Standard");
        }

        project["nozzle_volume_type"] = ConfigValue.Vector(physical);

        // 逐头工艺组合中延后的部分：每头多个子喷嘴（Hybrid）回 Unsupported，不猜。
        if (DeferredPerHead(project, printerConfig, heads) is { } deferred)
        {
            return SessionOutcome.Fail("Unsupported", deferred);
        }

        // 8 兼容：工艺与打印机。
        if (!vendor.CompatibleWith(process, printer, diagnostics))
        {
            return Fail("Process is incompatible with printer");
        }

        // 工艺跟随喷嘴与按喷嘴换耗材的输入。
        Dictionary<string, ConfigValue> editedProcess = PresetCombiner.Loaded(process, PresetCombiner.Print, diagnostics, withSafetyKeys: true);
        foreach (KeyValuePair<string, ConfigValue> kv in processOverrides ?? [])
        {
            editedProcess[kv.Key] = kv.Value;
        }

        // 在编工艺带共享列（id 0，按头设值的宽布局，如带 headEdits 存的用户预设）：比较编辑照原版只比共享列（PerHeadProcess.AllEditedKeys，父预设按其布局重排〔Lix reference_in_layout_of〕）。

        var loadedProcesses = new Dictionary<string, PerHeadPreset>(StringComparer.Ordinal);
        PerHeadPreset LoadProcess(string name)
        {
            if (!loadedProcesses.TryGetValue(name, out PerHeadPreset? p))
            {
                ResolvedPreset preset = vendor.Tree.Find(PresetCategory.Process, name)!;
                p = new PerHeadPreset(name, PresetCombiner.Loaded(preset, PresetCombiner.Print, diagnostics, withSafetyKeys: true), IsSystem: true) { Root = preset };
                loadedProcesses[name] = p;
            }

            return p;
        }

        // 用户工艺预设：自己写了兼容名单或条件时按它自己判兼容，否则按其系统父预设〔Lix fits〕。
        PerHeadPreset UserPerHead(UserPreset u)
        {
            bool ownRestrictions = false;
            foreach (KeyValuePair<string, string> kv in u.Values)
            {
                ownRestrictions |= kv.Key is "compatible_printers" or "compatible_printers_condition" && kv.Value.Length > 0;
            }

            return new PerHeadPreset(u.Preset.Name, PresetCombiner.Loaded(u.Preset, PresetCombiner.Print, diagnostics, withSafetyKeys: true), IsSystem: false)
            {
                Root = ownRestrictions ? u.Preset : vendor.Tree.Find(PresetCategory.Process, u.Inherits) is { Instantiable: true } root ? root : null,
                OwnRestrictions = ownRestrictions,
            };
        }

        PerHeadPreset selectedProcess = userProcess is null ? LoadProcess(process.Name) : UserPerHead(userProcess);

        // 手选的预设〔Lix resolve_chosen：系统或用户，可见与否〕：先找系统工艺，再找用户预设目录（只在要找时读；重组时用记下的那些）；需列对位的用户预设回 Unsupported。
        IReadOnlyList<UserPreset>? userProcesses = recompose?.Chosen;
        var chosenUsers = new List<UserPreset>();
        PerHeadPreset? ResolveChosen(string name)
        {
            if (vendor.Tree.Find(PresetCategory.Process, name) is { Instantiable: true } system)
            {
                return LoadProcess(system.Name);
            }

            if (userProcess is not null && string.Equals(userProcess.Preset.Name, name, StringComparison.Ordinal))
            {
                return selectedProcess;
            }

            if (userProcesses is null)
            {
                if (request.UserPresetDirectory is not { } directory || !Path.IsPathFullyQualified(directory))
                {
                    return null;
                }

                userProcesses = UserPresets.Load(vendor, directory).Processes;
            }

            foreach (UserPreset u in userProcesses)
            {
                if (!string.Equals(u.Preset.Name, name, StringComparison.Ordinal))
                {
                    continue;
                }

                if (u.NeedsColumnMapping)
                {
                    throw new PerHeadCompositionException("This user process preset needs per-head column mapping, which SliceCore does not do yet.");
                }

                if (!chosenUsers.Contains(u))
                {
                    chosenUsers.Add(u);
                }

                return UserPerHead(u);
            }

            return null;
        }
        PerHeadPreset? parentProcess = userProcess is null ? selectedProcess
            : vendor.Tree.Find(PresetCategory.Process, userProcess.Inherits) is { Instantiable: true } up ? LoadProcess(up.Name) : null;
        var perHead = new PerHeadInputs
        {
            Vendor = vendor,
            PrinterPreset = printer,
            Printer = printerConfig,
            Selected = selectedProcess,
            Edited = editedProcess,
            Parent = parentProcess,
            Project = project,
            Slots = filaments.Count,
            FollowsNozzle = request.ProcessFollowsNozzle,
            Diagnostics = diagnostics,
            CanonicalItems = CanonicalItems,
            Resolve = ResolveChosen,
            CompatibleOwn = (preset, machine) => vendor.CompatibleWith(preset, machine, diagnostics),
        };
        PerHeadState headState = PerHeadProcess.HeadState(perHead);

        // 按喷嘴换耗材：各槽换成其头喷嘴尺寸的版本，回读 filaments 为换后的名字。
        if (request.NozzleFilamentEnabled)
        {
            foreach (NozzleFilamentTarget target in NozzleFilamentPresets.Targets(vendor, headState, request.Printer, filaments, process, PresetConditions.Evaluator, diagnostics))
            {
                NozzleFilamentTarget t = target.Switches && request.NozzleKeep?.Invoke(target.Slot) == true
                    ? target with { To = target.From, Reason = NozzleFilamentReason.DirtyKept }
                    : target;
                request.NozzleReport?.Add(t);
                if (t.Switches && vendor.Tree.Find(PresetCategory.Filament, t.To) is { Instantiable: true })
                {
                    filaments[t.Slot] = t.To;
                }
            }
        }

        var filamentPresets = new List<ResolvedPreset>(filaments.Count);
        foreach (string name in filaments)
        {
            filamentPresets.Add(vendor.Tree.Find(PresetCategory.Filament, name)!);
        }

        // 各槽耗材覆盖值（读工程时）：键须是该耗材预设的键、值须读得成。
        List<IReadOnlyDictionary<string, ConfigValue>?>? filamentOverrides = null;
        if (request.FilamentOverrides is { } fos)
        {
            filamentOverrides = [];
            for (int i = 0; i < filamentPresets.Count; i++)
            {
                if (i >= fos.Count || fos[i] is not { } fo)
                {
                    filamentOverrides.Add(null);
                    continue;
                }

                if (Overrides(fo, PresetCombiner.Loaded(filamentPresets[i], PresetCombiner.Filament, diagnostics, withSafetyKeys: true), out string? bad) is not { } parsed)
                {
                    return Fail(bad!);
                }

                filamentOverrides.Add(parsed);
            }
        }

        // 组合〔Lix full_config_for_print(true)〕：工艺跟随喷嘴、有手选或流量选择（active）时按头取工艺来源；有派生头时在未展开的配置上组合每 (头 × 流量) 一列的工艺表（PerHeadProcess::compose），否
        // 则照常展开。每耗材一列时 filament_self_index = 1..N（原版 index_one_column_per_filament）。
        List<PerHeadSource>? sources = null;
        Dictionary<string, ConfigValue>? composed = null;
        if (PerHeadProcess.Active(request.ProcessFollowsNozzle, project))
        {
            sources = PerHeadProcess.HeadSources(perHead, headState, LoadProcess);
            if (sources.Exists(x => x.Derived || x.FlowChosen))
            {
                Dictionary<string, ConfigValue> unexpanded = PresetCombiner.CombineForPrintWith(printer, process, filamentPresets, maps, volumes, project, printerOverrides, processOverrides,
                    filamentOverrides, expand: false, diagnostics);
                if (PerHeadProcess.Compose(unexpanded, PerHeadProcess.AllEditedKeys(perHead), sources))
                {
                    composed = unexpanded;
                }
            }
        }

        composed ??= PresetCombiner.CombineForPrintWith(printer, process, filamentPresets, maps, volumes, project, printerOverrides, processOverrides,
            filamentOverrides, expand: true, diagnostics);
        int filamentCount = Elements(composed, "filament_diameter").Count;
        if (Elements(composed, ConfigTables.FilamentExtruderVariant).Count == Math.Max(1, filamentCount))
        {
            var self = new List<string>();
            for (int i = 1; i <= Math.Max(1, filamentCount); i++)
            {
                self.Add(i.ToString(CultureInfo.InvariantCulture));
            }

            composed[ConfigTables.FilamentSelfIndex] = ConfigValue.Vector(self);
        }

        if (userProcess is not null)
        {
            UserProcessIdentity(composed, userProcess, filamentPresets.Count);
        }

        var printerOwn = new HashSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, ConfigValue> kv in printer.Document.Entries)
        {
            printerOwn.Add(kv.Key);
        }

        DifferentSettings(composed, userProcess, processOverrides, parentProcess?.Config ?? selectedProcess.Config, printerOverrides,
            PresetCombiner.Loaded(printer, PresetCombiner.Printer, diagnostics, withSafetyKeys: true), filamentPresets, filamentOverrides, diagnostics, printerOwn);
        if (request.ProjectNames is { } names)
        {
            ProjectIdentity(composed, names, printer.Name, process.Name, filamentPresets);
        }

        if (request.ProjectFileValues is { } fileValues)
        {
            foreach (KeyValuePair<string, string> kv in fileValues)
            {
                if (Parse(kv.Key, kv.Value) is { } v)
                {
                    composed[kv.Key] = v;
                }
            }

            AlignColourFields(composed);
        }

        // U1-TCO 开关：Core 的 FullPrintConfig 带全部 13 个开关，组合结果照带；取值：工程覆盖 →已选过预设的会话的当前值（读工程时不看，取文件值）→ 本机默认 → 会话配置里的值 → Core 缺省（缺键按"开"的红线规则不变）。
        // 还没选过预设的新场景，导入时配置里已按缺省补了开关（与文件里写的分不开），所以先取本机默认。
        bool selected = current.Presets is not null;
        foreach (U1tcoSwitches.Switch sw in U1tcoSwitches.All)
        {
            string? text = switchOverrides is not null && switchOverrides.TryGetValue(sw.Key, out string? overridden) ? overridden
                : !request.FromProject && selected && before.TryGetValue(sw.Key, out string? kept) ? kept
                : request.SwitchDefaults is not null && request.SwitchDefaults.TryGetValue(sw.Key, out string? fallback) ? fallback
                : !request.FromProject && before.TryGetValue(sw.Key, out string? imported) ? imported
                : null;
            if (text is null)
            {
                if (!sw.Host)
                {
                    composed.TryAdd(sw.Key, ConfigValue.Scalar(sw.Default)); // 宿主开关缺键不补
                }
            }
            else if (U1tcoSwitches.Canonical(sw.Key, text) is { } canonical)
            {
                composed[sw.Key] = ConfigValue.Scalar(canonical);
            }
            else
            {
                return Fail(sw.Key + ": invalid value");
            }
        }

        if (recompose is not null)
        {
            recompose.Composed = composed;
            return SessionOutcome.Ok(current);
        }

        var pairs = new List<KeyValuePair<string, string>>(composed.Count);
        foreach (KeyValuePair<string, ConfigValue> kv in composed)
        {
            pairs.Add(new(kv.Key, Text(kv.Key, kv.Value)));
        }

        SessionConfig config = SessionConfig.FromFileConfig(pairs, [], out _, keepVolumeMap: request.ProjectFileValues?.ContainsKey("filament_volume_map") == true);

        // 变色或新加的槽重算冲刷量（原版 auto_calculate_flush "all"），请求自己给了矩阵时不算。
        if (request.ProjectOverrides?.ContainsKey("flush_volumes_matrix") != true)
        {
            SessionConfig? flushed = RecomputeFlush(config, origins, oldColours, flushDataDir, out string? flushProblem);
            if (flushProblem is not null)
            {
                return Fail(flushProblem);
            }

            config = flushed ?? config;
        }

        // 11 整体校验。
        if (SessionConfigValidation.FirstProblem(config.ExactMap) is { } problem)
        {
            return Fail(problem);
        }

        // 12 元数据与提交用的状态；换机型（型号或喷头数变了）时清各盘的耗材映射。
        string metadata = Metadata(request, filaments, maps, volumes, userProcess is not null, sources,
            request.ProjectNames is { } pn && pn.ProcessParent == process.Name ? pn.Process : null);
        bool machineChanged = (before.TryGetValue("printer_model", out string? priorModel) && printerConfig.TryGetValue("printer_model", out ConfigValue? nextModel)
                && !string.Equals(priorModel, nextModel.Text, StringComparison.Ordinal))
            || (before.ContainsKey("nozzle_diameter") && Items(before, "nozzle_diameter").Length != heads);
        ImmutableArray<DocumentPlate> plates = current.Plates;
        if (machineChanged)
        {
            ImmutableArray<DocumentPlate>.Builder b = ImmutableArray.CreateBuilder<DocumentPlate>(plates.Length);
            foreach (DocumentPlate plate in plates)
            {
                b.Add(plate with { Config = plate.Config.RemoveRange(PlateMapKeys) });
            }

            plates = b.MoveToImmutable();
        }

        return SessionOutcome.Ok(current with
        {
            Config = config,
            Plates = plates,
            Presets = new PresetSelectionState(requestJson, metadata, config)
            {
                Sources = new PresetSelectionSources(request, printer, process, userProcess, filamentPresets) { ChosenUserProcesses = chosenUsers, UserOverlay = userOverlay },
            },
        });
    }

    private static SessionOutcome Fail(string message) => SessionOutcome.Fail("ConfigurationInvalid", message);

    /// <summary>
    /// 逐头工艺组合中延后的输入：每头多个子喷嘴（打印机 <c>extruder_nozzle_stats</c>、喷嘴流量 Hybrid）时给出 Unsupported 消息；否则 null。手选 <c>extruder_process_choice</c>
    /// 、流量选择 <c>extruder_process_flow</c> 参与组合，record <c>extruder_process_preset</c> 照原版存进工程层。
    /// </summary>
    private static string? DeferredPerHead(Dictionary<string, ConfigValue> project, Dictionary<string, ConfigValue> printer, int heads)
    {
        if (Elements(printer, "extruder_nozzle_stats") is { } stats && stats.Count == heads && AnyNonEmpty(printer, "extruder_nozzle_stats"))
        {
            return PerHeadProcess.SeveralNozzlesMessage;
        }

        // 按头首选层高（extruder_layer_height）不在此拒绝：原版 full_config_for_print 两条分支都先做 apply_extruder_layer_height_plan，规划只用于切片，预设与工程保留输入值。会话配置同样保
        // 留输入值，规划在切片入口做（M4Inputs），与原版 Print::apply 收到的配置相同。

        if (project.TryGetValue("nozzle_volume_type", out ConfigValue? nvt))
        {
            foreach (string t in nvt.Elements)
            {
                if (t == "Hybrid")
                {
                    return PerHeadProcess.SeveralNozzlesMessage;
                }
            }
        }

        return null;
    }

    private static int IndexOfItem(IReadOnlyList<string> items, string s)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] == s)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool AnyNonEmpty(Dictionary<string, ConfigValue> project, string key)
    {
        if (!project.TryGetValue(key, out ConfigValue? v))
        {
            return false;
        }

        foreach (string e in v.Shape == ValueShape.Vector ? v.Elements : [v.Text])
        {
            if (e.Length > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>键值按原版读入后的各元素文本（逐头组合比较编辑用）；读不出时取原元素。</summary>
    internal static string[] CanonicalItems(string key, ConfigValue v) =>
        NativeOptionCodec.TryGetItems(key, Text(key, v), out string[] items) ? items : [.. v.Shape == ValueShape.Vector ? v.Elements : [v.Text]];

    /// <summary>Bed depth (mm): the Y extent of <c>printable_area</c>; null when it cannot be read.</summary>
    private static double? BedDepth(Dictionary<string, ConfigValue> printer)
    {
        double min = double.MaxValue, max = double.MinValue;
        foreach (string point in Elements(printer, "printable_area"))
        {
            int x = point.IndexOf('x', StringComparison.Ordinal);
            if (x < 0 || !double.TryParse(point.AsSpan(x + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double y) || !double.IsFinite(y))
            {
                return null;
            }

            min = Math.Min(min, y);
            max = Math.Max(max, y);
        }

        return max > min ? max - min : null;
    }

    /// <summary>
    /// 换打印机时原版重置的工程选项（TabPrinter 换了基础预设）：<c>nozzle_volume_type</c> 取新打印机的 <c>default_nozzle_volume_type</c>（原版先查 app 配置里为该机记住的流量，本库没有
    /// 这份记录，应用要保留的流量经 projectOverrides 传入，见已知差异）；<c>has_filament_switcher</c>、<c>enable_filament_dynamic_map</c> 回假；<c>
    /// prime_volume_mode</c> 新机不支持的模式回 Default（无多子喷嘴时没有 Saving，无快速冲刷时没有 Fast）。外来机型（Bambu H2D / H3C 的 Hybrid 喷嘴、Saving 冲刷）的工程转到 U1 时靠这
    /// 一步落到 U1 的值。请求里明确给出的键不动。
    /// </summary>
    private static void ResetForPrinterChange(Dictionary<string, ConfigValue> project, Dictionary<string, ConfigValue> printer, IReadOnlyDictionary<string, string>? overrides)
    {
        bool Given(string key) => overrides?.ContainsKey(key) == true;
        if (!Given("nozzle_volume_type") && Elements(printer, ConfigTables.DefaultNozzleVolumeType) is { Count: > 0 } defaults)
        {
            project["nozzle_volume_type"] = ConfigValue.Vector(new List<string>(defaults));
        }

        foreach (string key in (string[])["has_filament_switcher", "enable_filament_dynamic_map"])
        {
            if (!Given(key) && LixDefaults.DefaultValue(key) is { } off)
            {
                project[key] = off;
            }
        }

        if (!Given("prime_volume_mode") && project.TryGetValue("prime_volume_mode", out ConfigValue? mode) && LixDefaults.DefaultValue("prime_volume_mode") is { } plain)
        {
            bool multipleNozzles = false;
            foreach (string n in Elements(printer, "extruder_max_nozzle_count"))
            {
                multipleNozzles |= int.TryParse(n, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int c) && c > 1;
            }

            bool fastPurge = Elements(printer, "support_fast_purge_mode") is [var f] && f is "1" or "true";
            string m = mode.Text;
            if ((!multipleNozzles && !fastPurge) || (m == "Saving" && !multipleNozzles) || (m == "Fast" && !fastPurge))
            {
                project["prime_volume_mode"] = plain;
            }
        }
    }

    private static string? PreviousPrinter(DocumentState current)
    {
        if (current.Presets is not { } p)
        {
            return null;
        }

        using JsonDocument doc = JsonDocument.Parse(p.ResolvedJson);
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("printer", out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary>覆盖值（原版 apply_override）：每项须为字符串、键须是该层已有的键（不得为 inherits / includes）、值须能按原版严格读入。</summary>
    internal static Dictionary<string, ConfigValue>? Overrides(IReadOnlyDictionary<string, string> values, Dictionary<string, ConfigValue> layer, out string? error)
    {
        error = null;
        var parsed = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in values)
        {
            if (kv.Key is "inherits" or "includes" || !layer.ContainsKey(kv.Key) || kv.Value is null)
            {
                error = "Invalid option for preset category: " + kv.Key;
                return null;
            }

            if (!NativeOptionCodec.TryCanonicalize(kv.Key, kv.Value, out _, out string? why) || Parse(kv.Key, kv.Value) is not { } v)
            {
                error = why ?? ("Invalid option for preset category: " + kv.Key);
                return null;
            }

            parsed[kv.Key] = v;
        }

        return parsed;
    }

    /// <summary>每槽工程数组跟随来源槽（原版 remap_project_filament_arrays）；新槽颜色取耗材预设缺省色，其余取定义缺省；冲刷向量与矩阵同样搬移。</summary>
    private static void RemapProjectArrays(Dictionary<string, ConfigValue> project, List<int> origins, int oldCount, List<string> filaments, VendorPresets vendor)
    {
        int count = origins.Count;
        foreach (string key in PerFilamentProjectKeys)
        {
            if (!project.TryGetValue(key, out ConfigValue? v) || v.Elements.Count != oldCount)
            {
                continue;
            }

            IReadOnlyList<string> old = v.Elements;
            string? fallback = LixDefaults.DefaultValue(key) is { Elements.Count: > 0 } d ? d.Elements[0] : null;
            var items = new List<string>(count);
            for (int i = 0; i < count; i++)
            {
                if (origins[i] >= 0)
                {
                    items.Add(old[origins[i]]);
                }
                else if (key == "filament_colour")
                {
                    items.Add(PresetColour(vendor, filaments[i]));
                }
                else
                {
                    // 原版 resize 以首值补长，定义缺省非空时再改为缺省值。
                    items.Add(fallback ?? (i < old.Count ? old[i] : old[0]));
                }
            }

            project[key] = ConfigValue.Vector(items);
        }

        if (project.TryGetValue("flush_volumes_vector", out ConfigValue? vec) && vec.Elements.Count == 2 * oldCount)
        {
            IReadOnlyList<string> old = vec.Elements;
            var items = new List<string>(2 * count);
            for (int i = 0; i < count; i++)
            {
                int o = origins[i];
                items.Add(o >= 0 ? old[2 * o] : old[0]);
                items.Add(o >= 0 ? old[(2 * o) + 1] : old[1]);
            }

            project["flush_volumes_vector"] = ConfigValue.Vector(items);
        }

        if (!project.TryGetValue("flush_multiplier", out ConfigValue? mul) || !project.TryGetValue("flush_volumes_matrix", out ConfigValue? matrix)
            || !project.TryGetValue("flush_volumes_vector", out ConfigValue? vector) || vector.Elements.Count != 2 * count)
        {
            return;
        }

        int heads = Math.Max(1, mul.Elements.Count);
        int oldBlock = oldCount * oldCount;
        int block = count * count;
        if (matrix.Elements.Count != oldBlock * heads)
        {
            return;
        }

        var resized = new List<string>(block * heads);
        for (int h = 0; h < heads; h++)
        {
            for (int i = 0; i < count; i++)
            {
                for (int j = 0; j < count; j++)
                {
                    resized.Add(i == j ? "0"
                        : origins[i] >= 0 && origins[j] >= 0 ? matrix.Elements[(oldBlock * h) + (origins[i] * oldCount) + origins[j]]
                        : Num(D(vector.Elements[2 * i]) + D(vector.Elements[(2 * j) + 1])));
                }
            }
        }

        project["flush_volumes_matrix"] = ConfigValue.Vector(resized);
    }

    /// <summary>
    /// 工程数组对齐（原版 align_project_filament_arrays）：颜色表截断或补耗材缺省色；多色表单色项跟随颜色；喷嘴映射表按槽数；冲刷倍数按头数（补 1）；
    /// 矩阵不是 槽数²×头数 时由冲刷向量重建（保留能对上的旧格）。
    /// </summary>
    private static void AlignProjectArrays(Dictionary<string, ConfigValue> project, List<string> filaments, int heads, VendorPresets vendor)
    {
        int n = filaments.Count;
        var colours = new List<string>(project.TryGetValue("filament_colour", out ConfigValue? c) ? c.Elements : []);
        if (colours.Count > n)
        {
            colours.RemoveRange(n, colours.Count - n);
        }

        for (int i = colours.Count; i < n; i++)
        {
            colours.Add(PresetColour(vendor, filaments[i]));
        }

        project["filament_colour"] = ConfigValue.Vector(colours);
        if (project.TryGetValue("filament_multi_colors", out ConfigValue? multi))
        {
            var items = new List<string>(n);
            for (int i = 0; i < n; i++)
            {
                string m = i < multi.Elements.Count ? multi.Elements[i] : string.Empty;
                items.Add(m.Contains(' ', StringComparison.Ordinal) ? m : colours[i]);
            }

            project["filament_multi_colors"] = ConfigValue.Vector(items);
        }

        if (project.TryGetValue("filament_nozzle_map", out ConfigValue? nozzleMap))
        {
            project["filament_nozzle_map"] = ConfigValue.Vector(Resized(nozzleMap.Elements, n, "0"));
        }

        List<string> multiplier = project.TryGetValue("flush_multiplier", out ConfigValue? mv) ? [.. mv.Elements] : [];
        int oldHeads = Math.Max(1, multiplier.Count);
        if (multiplier.Count != heads)
        {
            multiplier = Resized(multiplier, heads, "1");
        }

        project["flush_multiplier"] = ConfigValue.Vector(multiplier);
        List<string> matrix = project.TryGetValue("flush_volumes_matrix", out ConfigValue? mx) ? [.. mx.Elements] : [];
        if (matrix.Count == n * n * heads)
        {
            return;
        }

        List<string> vector = project.TryGetValue("flush_volumes_vector", out ConfigValue? vv) ? [.. vv.Elements] : [];
        while (vector.Count < 2 * n)
        {
            vector.Add(vector.Count > 1 ? vector[vector.Count % 2] : "140");
        }

        vector = Resized(vector, 2 * n, "140");
        project["flush_volumes_vector"] = ConfigValue.Vector(vector);
        int oldFilaments = (int)(Math.Sqrt(matrix.Count / oldHeads) + 1e-6);
        int oldBlock = oldFilaments * oldFilaments;
        int block = n * n;
        var resized = new string[block * heads];
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < n; j++)
            {
                for (int h = 0; h < heads; h++)
                {
                    int at = (oldBlock * h) + (i * oldFilaments) + j;
                    bool kept = i < oldFilaments && j < oldFilaments && h < oldHeads && at < matrix.Count;
                    resized[(block * h) + (i * n) + j] = kept ? matrix[at] : i == j ? "0" : Num(D(vector[2 * i]) + D(vector[(2 * j) + 1]));
                }
            }
        }

        project["flush_volumes_matrix"] = ConfigValue.Vector(resized);
    }

    /// <summary>新槽的颜色：耗材预设的 default_filament_colour，否则 filament_colour 的首项，都没有时 #26A69A。</summary>
    private static string PresetColour(VendorPresets vendor, string name)
    {
        if (vendor.Tree.Find(PresetCategory.Filament, name) is { } f)
        {
            foreach (string key in (string[])["default_filament_colour", "filament_colour"])
            {
                if (VendorPresets.Strings(f, key) is { Count: > 0 } c && c[0].Length > 0)
                {
                    return c[0];
                }
            }
        }

        return DefaultColour;
    }

    /// <summary>打印机的缺省板（原版 get_default_bed_type）：default_bed_type 为合法板名（或旧的整数写法）时取它，否则按机型 id（SM_U1 → Textured PEI Plate）。</summary>
    private static string DefaultPlate(Dictionary<string, ConfigValue> printer, VendorPresets vendor)
    {
        if (printer.TryGetValue("default_bed_type", out ConfigValue? d) && d.Text.Length > 0)
        {
            int named = Array.IndexOf(BedTypes, d.Text);
            if (named > 0)
            {
                return d.Text;
            }

            if (int.TryParse(d.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int legacy) && legacy > 0 && legacy < BedTypes.Length)
            {
                return BedTypes[legacy];
            }
        }

        string model = printer.TryGetValue("printer_model", out ConfigValue? pm) ? pm.Text : string.Empty;
        string modelId = string.Empty;
        foreach (VendorModel m in vendor.Models)
        {
            if (string.Equals(m.Name, model, StringComparison.Ordinal))
            {
                modelId = m.ModelId;
            }
        }

        return modelId switch
        {
            "BL-P001" or "BL-P002" or "C13" => "Cool Plate",
            "SM_U1" => "Textured PEI Plate",
            _ => "High Temp Plate",
        };
    }

    /// <summary>不在该机所列板型中的板（"Default Plate" 除外）改为缺省板，缺省板也不在列时取所列第一种（原版 correct_bed_type）。</summary>
    private static void CorrectBedType(Dictionary<string, ConfigValue> project, Dictionary<string, ConfigValue> printer, string fallback)
    {
        if (!project.TryGetValue("curr_bed_type", out ConfigValue? cur))
        {
            return;
        }

        var cfg = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string key in (string[])["printer_model", "support_multi_bed_types"])
        {
            if (printer.TryGetValue(key, out ConfigValue? v))
            {
                cfg[key] = v.Text;
            }
        }

        string[] plates = SessionConfigValidation.PlatesOf(cfg);
        if (cur.Text == "Default Plate" || Array.IndexOf(plates, cur.Text) >= 0 || plates.Length == 0)
        {
            return;
        }

        project["curr_bed_type"] = ConfigValue.Scalar(Array.IndexOf(plates, fallback) >= 0 ? fallback : plates[0]);
    }

    /// <summary>
    /// 新槽与变色槽的冲刷量行列换成缺省冲刷量（原版选择后的 auto_flush_slot；缺省量取 <see cref="FlushVolumes.Defaults"/>，与 flush-defaults 同一份计算）。去往支撑耗材的格不写（原版不写）；混
    /// 色槽不动。没有要重算的槽时返回 null；算不了时返回 null 并给出 <paramref name="problem"/>。
    /// </summary>
    internal static SessionConfig? RecomputeFlush(SessionConfig config, List<int> origins, string[] oldColours, string? flushDataDir, out string? problem)
    {
        problem = null;
        Dictionary<string, string> map = Map(config);
        string[] colours = Items(map, "filament_colour");
        string[] cells = Items(map, "flush_volumes_matrix");
        if (cells.Length == 0)
        {
            return null;
        }

        var slots = new List<int>();
        for (int i = 0; i < colours.Length && i < origins.Count; i++)
        {
            int o = origins[i];
            if (o < 0 || o >= oldColours.Length || !string.Equals(oldColours[o], colours[i], StringComparison.Ordinal))
            {
                slots.Add(i);
            }
        }

        if (slots.Count == 0)
        {
            return null;
        }

        if (flushDataDir is null)
        {
            problem = "Flush data resources are not available: the worker was started without --resources.";
            return null;
        }

        FlushDefaultsResult defaults;
        try
        {
            defaults = FlushVolumes.Defaults(map, flushDataDir);
        }
        catch (FlushDefaultsException e)
        {
            problem = e.Message;
            return null;
        }

        int n = defaults.Filaments;
        if (cells.Length != defaults.Heads * n * n)
        {
            return null;
        }

        string[] support = Items(map, "filament_is_support");
        var physical = new HashSet<int>(defaults.PhysicalSlots);
        for (int head = 0; head < defaults.Heads; head++)
        {
            double[] m = defaults.DefaultMatrices[head];
            int offset = head * n * n;
            foreach (int slot in slots)
            {
                if (!physical.Contains(slot))
                {
                    continue;
                }

                for (int other = 0; other < n; other++)
                {
                    if (other == slot || !physical.Contains(other))
                    {
                        continue;
                    }

                    cells[offset + (other * n) + slot] = NativeOptionCodec.FormatG(m[(other * n) + slot]);
                    if (!(other < support.Length && support[other] is "1" or "true"))
                    {
                        cells[offset + (slot * n) + other] = NativeOptionCodec.FormatG(m[(slot * n) + other]);
                    }
                }
            }
        }

        return config.With("flush_volumes_matrix", NativeOptionCodec.BuildVector("flush_volumes_matrix", cells));
    }

    /// <summary>
    /// 读工程时选中的预设名与继承：组合用的系统预设与 <paramref name="names"/> 记下的父预设相同时换成选中的名（按喷嘴换过的槽仍用换后的系统预设，继承为空）；<c>inherits_group</c> 为 工艺、各耗材、打印机 的
    /// inherits，全空时不写。
    /// </summary>
    private static void ProjectIdentity(Dictionary<string, ConfigValue> composed, ProjectPresetNames names, string printer, string process,
        List<ResolvedPreset> filaments)
    {
        bool sameProcess = names.ProcessParent == process;
        bool samePrinter = names.PrinterParent == printer;
        var inherits = new List<string> { sameProcess ? names.ProcessInherits : string.Empty };
        var filamentNames = new List<string>(filaments.Count);
        for (int i = 0; i < filaments.Count; i++)
        {
            bool same = i < names.Filaments.Count && names.FilamentParents[i] == filaments[i].Name;
            filamentNames.Add(same ? names.Filaments[i] : filaments[i].Name);
            // 换成的用户耗材预设写其 inherits；系统预设为空。
            inherits.Add(same ? names.FilamentInherits[i] : filaments[i].UserOrigin?.Inherits ?? string.Empty);
        }

        inherits.Add(samePrinter ? names.PrinterInherits : string.Empty);
        composed["print_settings_id"] = ConfigValue.Scalar(sameProcess ? names.Process : process);
        composed["filament_settings_id"] = ConfigValue.Vector(filamentNames);
        composed["printer_settings_id"] = ConfigValue.Scalar(samePrinter ? names.Printer : printer);
        if (inherits.Exists(x => x.Length > 0))
        {
            composed["inherits_group"] = ConfigValue.Vector(inherits);
        }
    }

    /// <summary>
    /// 耗材颜色列对齐〔Lix <c>EnsureFilamentColorFieldsAligned</c>〕：<c>filament_multi_colors</c> / <c>filament_colour_mode</c>补齐或截到 <c>
    /// filament_colour</c> 的项数（补齐重复末项，空时取定义缺省），模式只留 0 / 1，新补的、空的或单色分段的多色项换成该槽颜色。
    /// </summary>
    private static void AlignColourFields(Dictionary<string, ConfigValue> config)
    {
        if (!config.TryGetValue("filament_colour", out ConfigValue? colour))
        {
            return;
        }

        IReadOnlyList<string> colours = Elements(colour);
        int n = colours.Count;
        List<string> multi = Aligned(config, "filament_multi_colors", n, out int oldMulti);
        List<string> modes = Aligned(config, "filament_colour_mode", n, out _);
        for (int i = 0; i < n; i++)
        {
            bool segment = modes[i] == "0";
            modes[i] = segment ? "0" : "1";
            bool singleOrEmpty = multi[i].Length == 0 || !multi[i].Contains('|', StringComparison.Ordinal);
            if (i >= oldMulti || multi[i].Length == 0 || (segment && singleOrEmpty))
            {
                multi[i] = colours[i];
            }
        }

        config["filament_multi_colors"] = ConfigValue.Vector(multi);
        config["filament_colour_mode"] = ConfigValue.Vector(modes);
    }

    private static List<string> Aligned(Dictionary<string, ConfigValue> config, string key, int n, out int oldCount)
    {
        var items = new List<string>(config.TryGetValue(key, out ConfigValue? v) ? Elements(v) : []);
        oldCount = items.Count;
        if (items.Count == 0 && n > 0 && LixDefaults.DefaultValue(key) is { } d && Elements(d) is { Count: > 0 } de)
        {
            items.Add(de[0]);
        }

        while (items.Count > n)
        {
            items.RemoveAt(items.Count - 1);
        }

        while (items.Count < n)
        {
            items.Add(items.Count > 0 ? items[^1] : string.Empty);
        }

        return items;
    }

    /// <summary>
    /// 用户工艺的继承与差异记录（原版 full_fff_config 的 inherits_group / different_settings_to_system）：工艺一项为用户工艺的；耗材项沿用组合已写的（用户耗材预设的 inherits 与差异记录）
    /// ，没有时为空。
    /// </summary>
    internal static void UserProcessIdentity(Dictionary<string, ConfigValue> composed, UserPreset process, int filaments)
    {
        IReadOnlyList<string> oldInherits = composed.TryGetValue("inherits_group", out ConfigValue? ig) && ig.Shape == ValueShape.Vector && ig.Elements.Count == filaments + 2
            ? ig.Elements : [];
        IReadOnlyList<string> oldDifferent = composed.TryGetValue("different_settings_to_system", out ConfigValue? dg) && dg.Shape == ValueShape.Vector
            && dg.Elements.Count == filaments + 2 ? dg.Elements : [];
        var inherits = new List<string> { process.Inherits };
        var different = new List<string>();
        var keys = new List<string>();
        foreach (KeyValuePair<string, string> kv in process.Values)
        {
            if (Array.IndexOf(IgnoredDiffKeys, kv.Key) < 0)
            {
                keys.Add(kv.Key);
            }
        }

        StableSortOrdinal(keys);
        different.Add(string.Join(';', keys));
        for (int i = 0; i <= filaments; i++)
        {
            bool slot = i < filaments;
            inherits.Add(slot && oldInherits.Count > 0 ? oldInherits[i + 1] : string.Empty);
            different.Add(slot && oldDifferent.Count > 0 ? oldDifferent[i + 1] : string.Empty);
        }

        composed["inherits_group"] = ConfigValue.Vector(inherits);
        if (keys.Count > 0 || different.Exists(x => x.Length > 0))
        {
            composed["different_settings_to_system"] = ConfigValue.Vector(different);
        }
    }

    /// <summary>
    /// 与系统预设不同的键（<c>different_settings_to_system</c>）：工艺一项为在编工艺与其系统父预设取值不同的键（用户工艺另含其文件所列的键），打印机一项为覆盖后与预设取值不同的键，各耗材（系统预设）为该槽的覆盖键，用户耗材预
    /// 设见<see cref="UserFilamentDifferences"/>；按字节序、去重、去掉 inherits 与 *_settings_id，分号相连；全空时不写。只比 <c>processOverrides</c> / <c>
    /// printerOverrides</c> 的键：其余键与预设相同。
    /// </summary>
    private static void DifferentSettings(Dictionary<string, ConfigValue> composed, UserPreset? user, Dictionary<string, ConfigValue>? processOverrides,
        Dictionary<string, ConfigValue> processBase, Dictionary<string, ConfigValue>? printerOverrides, Dictionary<string, ConfigValue> printerBase,
        List<ResolvedPreset> filamentPresets, List<IReadOnlyDictionary<string, ConfigValue>?>? filamentOverrides, ConfigDiagnostics diagnostics,
        HashSet<string>? printerOwn = null)
    {
        int filaments = filamentPresets.Count;
        var process = new SortedSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in user?.Values ?? [])
        {
            if (Array.IndexOf(IgnoredDiffKeys, kv.Key) < 0)
            {
                process.Add(kv.Key);
            }
        }

        AddChanged(process, processOverrides, processBase);
        var machine = new SortedSet<string>(StringComparer.Ordinal);
        AddChanged(machine, printerOverrides, printerBase, printerOwn);
        // 读工程时各槽耗材的覆盖值都是与系统预设不同的键。
        var slots = new List<string>(filaments);
        for (int i = 0; i < filaments; i++)
        {
            IReadOnlyDictionary<string, ConfigValue>? slotOverrides = filamentOverrides is not null && i < filamentOverrides.Count ? filamentOverrides[i] : null;
            if (UserFilamentDifferences(filamentPresets[i], slotOverrides, diagnostics) is { } userKeys)
            {
                slots.Add(userKeys);
                continue;
            }

            var keys = new SortedSet<string>(StringComparer.Ordinal);
            if (slotOverrides is { } fo)
            {
                foreach (KeyValuePair<string, ConfigValue> kv in fo)
                {
                    keys.Add(kv.Key);
                }
            }

            slots.Add(string.Join(';', keys));
        }

        if (process.Count == 0 && machine.Count == 0 && slots.TrueForAll(x => x.Length == 0))
        {
            return;
        }

        var entries = new List<string> { string.Join(';', process) };
        entries.AddRange(slots);

        entries.Add(string.Join(';', machine));
        composed["different_settings_to_system"] = ConfigValue.Vector(entries);
    }

    /// <summary>
    /// 用户耗材预设槽的差异记录项〔Snapmaker Orca v2.4.1 PresetBundle.cpp 多耗材分支〕：继承式预设为该槽的完整值（预设生效值叠上<paramref name="overrides"/>）与系统父预设取值不同的键（两边都有
    /// 的键，按字节序，去掉 inherits 与 *_settings_id），分号相连；独立预设为空（原版没有父预设可比）；系统预设为 null（调用方照系统预设的写法）。
    /// </summary>
    internal static string? UserFilamentDifferences(ResolvedPreset filament, IReadOnlyDictionary<string, ConfigValue>? overrides, ConfigDiagnostics diagnostics)
    {
        if (filament.UserOrigin is not { } origin)
        {
            return null;
        }

        if (origin.Parent is not { } parent)
        {
            return string.Empty;
        }

        Dictionary<string, ConfigValue> mine = PresetCombiner.Loaded(filament, PresetCombiner.Filament, diagnostics, withSafetyKeys: true);
        foreach (KeyValuePair<string, ConfigValue> kv in overrides ?? new Dictionary<string, ConfigValue>())
        {
            mine[kv.Key] = kv.Value;
        }

        Dictionary<string, ConfigValue> parentValues = PresetCombiner.Loaded(parent, PresetCombiner.Filament, diagnostics, withSafetyKeys: true);
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, ConfigValue> kv in mine)
        {
            if (Array.IndexOf(IgnoredDiffKeys, kv.Key) < 0 && parentValues.TryGetValue(kv.Key, out ConfigValue? p)
                && !SameItems(CanonicalItems(kv.Key, kv.Value), CanonicalItems(kv.Key, p), floatDefault: false))
            {
                keys.Add(kv.Key);
            }
        }

        return string.Join(';', keys);
    }

    /// <param name="own">预设链自己写了的键；给出时，不在其中（值取自原版缺省）且缺省字面量为 float 的键按 double(float) 比较（<see cref="LixDefaults.Entry.FloatLiteral"/>）。</param>
    private static void AddChanged(SortedSet<string> keys, Dictionary<string, ConfigValue>? overrides, Dictionary<string, ConfigValue> preset, HashSet<string>? own = null)
    {
        foreach (KeyValuePair<string, ConfigValue> kv in overrides ?? [])
        {
            if (Array.IndexOf(IgnoredDiffKeys, kv.Key) < 0
                && (!preset.TryGetValue(kv.Key, out ConfigValue? before) || !SameItems(CanonicalItems(kv.Key, kv.Value), CanonicalItems(kv.Key, before),
                    own is not null && !own.Contains(kv.Key) && LixDefaults.TryGet(kv.Key, out LixDefaults.Entry e) && e.FloatLiteral && !e.Nullable)))
            {
                keys.Add(kv.Key);
            }
        }
    }

    /// <summary>
    /// 两边各项相同。<paramref name="floatDefault"/> 时预设一边是原版的 float 字面量缺省（原版 <c>ConfigOptionFloat(s)</c> 存 double(float(x))，与文件读入的 double 精
    /// 确比较）：数值项比 double 与 double(float)，例如文件 0.01 与缺省 0.01f 不同。
    /// </summary>
    internal static bool SameItems(string[] value, string[] preset, bool floatDefault)
    {
        if (!floatDefault)
        {
            return value.AsSpan().SequenceEqual(preset);
        }

        if (value.Length != preset.Length)
        {
            return false;
        }

        for (int i = 0; i < value.Length; i++)
        {
            bool percent = value[i].EndsWith('%') && preset[i].EndsWith('%');
            string a = percent ? value[i][..^1] : value[i];
            string b = percent ? preset[i][..^1] : preset[i];
            if (double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out double x) && double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out double y))
            {
                if (x != (double)(float)y)
                {
                    return false;
                }
            }
            else if (!string.Equals(value[i], preset[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static void StableSortOrdinal(List<string> keys)
    {
        string[] a = [.. keys];
        Collections.StableSort.Sort(a.AsSpan(), Comparer<string>.Create(string.CompareOrdinal));
        keys.Clear();
        keys.AddRange(a);
    }

    /// <summary>
    /// <c>selection</c> 读回：键按字母序。<c>processSources</c> 为每头一项 {head, preset, derived, reason}（reason 为原版PerHeadProcess::Reason 的整数）；工艺
    /// 不跟随喷嘴（inactive）或规则不开（单头、非 Snapmaker 打印机）时为空数组。
    /// </summary>
    private static string Metadata(PresetSelectionRequest request, List<string> filaments, List<int> maps, List<int> volumes, bool processIsUser, List<PerHeadSource>? sources,
        string? selectedProcess = null)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            WriteInts(w, "filamentMaps", maps);
            WriteInts(w, "filamentVolumeMaps", volumes);
            w.WriteStartArray("filaments");
            foreach (string f in filaments)
            {
                w.WriteStringValue(f);
            }

            w.WriteEndArray();
            w.WriteBoolean("nozzleFilamentEnabled", request.NozzleFilamentEnabled);
            w.WriteString("printer", request.Printer);
            w.WriteString("process", request.Process);
            w.WriteBoolean("processFollowsNozzle", request.ProcessFollowsNozzle);
            w.WriteBoolean("processIsUser", processIsUser);
            w.WriteStartArray("processSources");
            foreach (PerHeadSource s in sources ?? [])
            {
                w.WriteStartObject();
                w.WriteBoolean("derived", s.Derived);
                w.WriteNumber("head", s.Head);
                // 非派生头的来源就是选中的工艺预设（原版 source.preset = &selected，读工程时为内嵌预设）。
                w.WriteString("preset", !s.Derived && selectedProcess is not null ? selectedProcess : s.Preset.Name);
                w.WriteNumber("reason", (int)s.Reason);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteNumber("schemaVersion", 1);
            w.WriteString("vendor", request.Vendor);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteInts(Utf8JsonWriter w, string name, List<int> values)
    {
        w.WriteStartArray(name);
        foreach (int v in values)
        {
            w.WriteNumberValue(v);
        }

        w.WriteEndArray();
    }

    // ---- 文本与值 ----

    /// <summary>原版序列化文本 → 组合用的值（字符串向量按 C 风格转义拆，其余向量按逗号拆）；读不出时 null。</summary>
    internal static ConfigValue? Parse(string key, string text)
    {
        if (!LixDefaults.TryGet(key, out LixDefaults.Entry e) || !e.Type.EndsWith('s'))
        {
            return ConfigValue.Scalar(text);
        }

        if (e.Type == "coStrings")
        {
            return ConfigTextCodec.TryDecodeStringVector(text, out string[] el) ? ConfigValue.Vector(el) : null;
        }

        return ConfigValue.Vector(ConfigTextCodec.SplitElements(text, ','));
    }

    internal static string Text(string key, ConfigValue v)
    {
        if (v.Shape != ValueShape.Vector)
        {
            return v.Text;
        }

        bool strings = LixDefaults.TryGet(key, out LixDefaults.Entry e) && e.Type == "coStrings";
        return strings ? ConfigTextCodec.EncodeStringVector(v.Elements) : string.Join(',', v.Elements);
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

    private static string[] Items(Dictionary<string, string> map, string key) =>
        map.TryGetValue(key, out string? text) && NativeOptionCodec.TryGetItems(key, text, out string[] items) ? items : [];

    private static IReadOnlyList<string> Elements(ConfigValue v) => v.Shape == ValueShape.Vector ? v.Elements : [v.Text];

    private static IReadOnlyList<string> Elements(Dictionary<string, ConfigValue> d, string key) =>
        d.TryGetValue(key, out ConfigValue? v) ? (v.Shape == ValueShape.Vector ? v.Elements : [v.Text]) : [];

    private static List<int> Repeat(int v, int n)
    {
        var list = new List<int>(n);
        for (int i = 0; i < n; i++)
        {
            list.Add(v);
        }

        return list;
    }

    private static List<string> Texts(List<int> values)
    {
        var list = new List<string>(values.Count);
        foreach (int v in values)
        {
            list.Add(v.ToString(CultureInfo.InvariantCulture));
        }

        return list;
    }

    private static List<string> Resized(IReadOnlyList<string> items, int n, string fill)
    {
        var list = new List<string>(n);
        for (int i = 0; i < n; i++)
        {
            list.Add(i < items.Count ? items[i] : fill);
        }

        return list;
    }

    private static double D(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;

    private static string Num(double v) => NativeOptionCodec.FormatG(v);
}
