using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using SlicerNet.Core.Config;
using SlicerNet.Core.Macro;

namespace SlicerNet.Core.Session;

/// <summary>一次工程配置编辑的结果：成功时为提交用的状态与工程事实，失败时为码与文字（权威不变）。</summary>
public sealed record ProjectEditOutcome(string Code, string? Message, DocumentState? State = null, ProjectFacts? Facts = null)
{
    public bool Succeeded => Code == SessionOutcome.Success;

    internal static ProjectEditOutcome Fail(string code, string? message) => new(code, message);
}

/// <summary>
/// 工程模式的配置编辑：全局编辑层、盘配置、对象配置、耗材预设、打印机的预览与切换。照原生〔RC2 project_state.inc〕。只建候选，不提交；判定次序与文字照原生入口（Worker 层与修订号在命令里）。复用模型模式的同类实现：
/// configure 的键检查与单值展开（<see cref="SessionConfig.ApplyLayer"/>）、plate-op settings（<see cref="ModelPlateEdit"/>）、object-config（
/// <see cref="ObjectConfigEdit"/>）、select-presets 的组合（<see cref="PresetSelection.Select"/>）。
/// </summary>
public static class ProjectConfigEdit
{
    public const int MaxPlateRequestBytes = 131072;

    private const string Invalid = "InvalidArgument";
    private const string ConfigInvalid = "ConfigurationInvalid";
    private const string Unsupported = "Unsupported";
    private const string FlushKey = "flush_volumes_matrix";
    private const string BedKey = "curr_bed_type";

    /// <summary>盘层专有、不能全局编辑的键。</summary>
    private static readonly string[] PlateOnlyKeys = ["first_layer_print_sequence", "other_layers_print_sequence", "other_layers_print_sequence_nums"];

    /// <summary>编辑层可以与盘配置同时有的键（盘配置胜出）。</summary>
    private static readonly string[] SharedPlateKeys = ["curr_bed_type", "print_sequence", "spiral_mode"];

    private static readonly JsonWriterOptions WriterOptions = new() { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // ---- project-set-configuration ----

    /// <summary>整层替换全局编辑层。<paramref name="overrides"/> 为完整的新层（对象；{} 清空）。</summary>
    public static ProjectEditOutcome SetGlobal(DocumentState state, ProjectFacts facts, JsonElement overrides, string? flushDataDir)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.ConfigurationSupported)
        {
            return Fail(Unsupported, facts.ConfigurationError.Length == 0 ? "Project preset reconstruction unsupported"
                : "Project preset reconstruction unsupported: " + facts.ConfigurationError);
        }

        if (overrides.ValueKind != JsonValueKind.Object)
        {
            return Fail(ConfigInvalid, "Global configuration must be a JSON object of native serialized strings");
        }

        // 原版 nlohmann::json 对象为 std::map：键按字节序、同名后者为准。
        var request = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty p in overrides.EnumerateObject())
        {
            request[p.Name] = p.Value;
        }

        ImmutableSortedDictionary<string, string>.Builder layer = DocumentState.EmptySettings.ToBuilder();
        foreach ((string key, JsonElement value) in request)
        {
            if (U1tcoSwitches.IsRetired(key))
            {
                continue;   // 退役开关（负责人 12-18）：任何值都接受并丢弃，不进编辑层（D-TCO-036 第 8 节）
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                return Fail(ConfigInvalid, "Option values must be native serialized strings");
            }

            if (Array.IndexOf(PlateOnlyKeys, key) >= 0)
            {
                return Fail(ConfigInvalid, "Plate-only option cannot be edited globally: " + key);
            }

            if (key is "inherits" or "includes")
            {
                return Fail(ConfigInvalid, "Preset inheritance cannot be edited: " + key);
            }

            if (key == SessionConfig.CalibrationKey)
            {
                return Fail(ConfigInvalid, "u1tco_machine_calibration is injected by the application and cannot be edited");
            }

            if (!NativeOptionCodec.IsKnown(key))
            {
                return Fail(ConfigInvalid, "Unknown option: " + key);
            }

            if (Array.IndexOf(SharedPlateKeys, key) < 0)
            {
                foreach (DocumentPlate plate in state.Plates)
                {
                    if (plate.Config.ContainsKey(key))
                    {
                        return Fail(ConfigInvalid, key + " is set per plate (plate " + (FileIndex(facts, plate) + 1).ToString(CultureInfo.InvariantCulture)
                            + "); per-plate parameters are not editable");
                    }
                }
            }

            string text = value.GetString()!;
            // 键名不变的旧值改写照原版：RC2 set_deserialize_strict 内走 handle_legacy，其后 apply_only 只取原键名。
            if (Config.ConfigTables.RewriteLegacy(key, text) is { } legacy && legacy.Key == key)
            {
                text = legacy.Text;
            }

            if (!NativeOptionCodec.TryCanonicalize(key, text, out _, out _))
            {
                return Fail(ConfigInvalid, key + ": invalid value");
            }

            layer[key] = text;
        }

        // 改颜色而没给 filament_multi_colors：单色项跟随新颜色。
        if (layer.TryGetValue("filament_colour", out string? colourText) && !layer.ContainsKey("filament_multi_colors")
            && NativeOptionCodec.TryGetItems("filament_colour", colourText, out string[] colours))
        {
            SessionConfig baseConfig = ProjectLoad.WithLayer(state.Config, facts.GlobalOverrides, out _) ?? state.Config;
            string[] multi = baseConfig.TryGet("filament_multi_colors", out string stored) && NativeOptionCodec.TryGetItems("filament_multi_colors", stored, out string[] m)
                ? m : [];
            var next = new string[colours.Length];
            for (int i = 0; i < next.Length; i++)
            {
                string entry = i < multi.Length ? multi[i] : string.Empty;
                next[i] = entry.Contains(' ', StringComparison.Ordinal) ? entry : colours[i];
            }

            layer["filament_multi_colors"] = NativeOptionCodec.BuildVector("filament_multi_colors", next);
        }

        // 改颜色而没给冲刷矩阵、各盘也没有自己的矩阵时，变色槽的冲刷量按第一块盘重算后写进层里。
        bool plateFlush = false;
        foreach (DocumentPlate plate in state.Plates)
        {
            plateFlush |= plate.Config.ContainsKey(FlushKey);
        }

        ImmutableSortedDictionary<string, string> candidateLayer = layer.ToImmutable();
        if (candidateLayer.ContainsKey("filament_colour") && !candidateLayer.ContainsKey(FlushKey) && !plateFlush && !state.Plates.IsEmpty)
        {
            DocumentPlate first = state.Plates[0];
            if (ProjectLoad.Effective(state, facts, first, out _, out string? currentProblem) is not { } current)
            {
                return Fail(ConfigInvalid, currentProblem);
            }

            if (ProjectLoad.Effective(state, facts, first, out _, out string? candidateProblem, candidateLayer) is not { } candidate)
            {
                return Fail(ConfigInvalid, candidateProblem);
            }

            ImmutableSortedDictionary<string, string>.Builder b = candidate.Map.ToBuilder();
            if (SessionConfig.RecomputeFlushForRecolouredSlots(current.Map, b, flushDataDir) is { } flushProblem)
            {
                return Fail(ConfigInvalid, flushProblem);
            }

            if (b.TryGetValue(FlushKey, out string? flush) && (!candidate.TryGet(FlushKey, out string before) || !string.Equals(before, flush, StringComparison.Ordinal)))
            {
                candidateLayer = candidateLayer.SetItem(FlushKey, flush);
            }
        }

        ProjectFacts nextFacts = facts with { GlobalOverrides = candidateLayer };
        if (ValidationProblem(state, nextFacts) is { } problem)
        {
            return Fail(ConfigInvalid, problem);
        }

        return new ProjectEditOutcome(SessionOutcome.Success, null, state, nextFacts);
    }

    // ---- project-plate-settings ----

    /// <summary>一块盘的设置。<paramref name="settings"/> 为 <c>{name?, config}</c>，<paramref name="requestBytes"/> 为其 UTF-8 字节数。</summary>
    public static ProjectEditOutcome PlateSettings(DocumentState state, ProjectFacts facts, ulong plateEntityId, JsonElement settings, int requestBytes)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (requestBytes > MaxPlateRequestBytes)
        {
            return Fail(Invalid, "Plate request exceeds budget");
        }

        if (!facts.ConfigurationSupported)
        {
            return Fail(Unsupported, "Project preset reconstruction unsupported");
        }

        if (settings.ValueKind != JsonValueKind.Object || !settings.TryGetProperty("config", out JsonElement config))
        {
            return Fail(Invalid, "Plate request requires config");
        }

        foreach (JsonProperty p in settings.EnumerateObject())
        {
            if (p.Name is not ("name" or "config"))
            {
                return Fail(Invalid, "Unknown plate request field");
            }
        }

        int k = -1;
        for (int i = 0; i < state.Plates.Length; i++)
        {
            if (state.Plates[i].EntityId == plateEntityId)
            {
                k = i;
            }
        }

        if (k < 0)
        {
            return Fail(Invalid, "Unknown project plate");
        }

        string? name = null;
        if (settings.TryGetProperty("name", out JsonElement ne))
        {
            if (ne.ValueKind != JsonValueKind.String)
            {
                return Fail(Invalid, "name must be a string");
            }

            name = ne.GetString()!;
            if (Encoding.UTF8.GetByteCount(name) > 255 || name.Contains('\0', StringComparison.Ordinal))
            {
                return Fail(Invalid, "name must be UTF-8 without NUL, at most 255 bytes");
            }
        }

        DocumentPlate plate = state.Plates[k];
        if (ProjectLoad.Effective(state, facts, plate, out _, out string? beforeProblem) is not { } before)
        {
            return Fail(ConfigInvalid, beforeProblem);
        }

        ImmutableSortedDictionary<string, string>.Builder record = plate.Config.ToBuilder();
        bool wasSpiral = record.TryGetValue("spiral_mode", out string? previous) && previous == "1";
        bool enabling = !wasSpiral && config.ValueKind == JsonValueKind.Object && config.TryGetProperty("spiral_mode", out JsonElement sm)
            && sm.ValueKind == JsonValueKind.String && sm.ValueEquals("1");
        if (ModelPlateEdit.PatchPlateSettings(record, config, before) is { } patchError)
        {
            return Fail(ConfigInvalid, patchError);
        }

        DocumentPlate patched = plate with { Config = record.ToImmutable() };
        if (name is not null)
        {
            patched = patched with { Name = name };
        }

        ImmutableArray<DocumentObject> objects = state.Objects;
        if (enabling)
        {
            SortedSet<int> mine = PlateObjects(state, plate);
            foreach (DocumentPlate other in state.Plates)
            {
                if (other.EntityId != plateEntityId)
                {
                    foreach (int o in PlateObjects(state, other))
                    {
                        if (mine.Contains(o))
                        {
                            return Fail(Invalid, "Spiral vase cannot change an object shared with another plate");
                        }
                    }
                }
            }

            objects = ModelPlateEdit.SpiralOverrides(objects, mine);
        }

        DocumentState next = state with { Plates = state.Plates.SetItem(k, patched), Objects = objects };
        if (ValidationProblem(next, facts) is { } problem)
        {
            return Fail(ConfigInvalid, problem);
        }

        return new ProjectEditOutcome(SessionOutcome.Success, null, next, facts);
    }

    // ---- project-object-config ----

    /// <summary>
    /// 对象（<paramref name="volumeId"/> = -1）或部件自身的设置：对象与部件按摘要 ID 找，补丁与模型模式 object-config 相同（<see cref="ObjectConfigEdit.Apply"/>），校验基础
    /// 为全局有效配置（组合结果 + 编辑层）。
    /// </summary>
    public static ProjectEditOutcome ObjectConfig(DocumentState state, ProjectFacts facts, ulong objectId, long volumeId, JsonElement config)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        int oi = -1;
        for (int i = 0; i < state.Objects.Length; i++)
        {
            if (state.Objects[i].Id == objectId)
            {
                oi = i;
            }
        }

        if (oi < 0)
        {
            return Fail(Invalid, "Unknown project object");
        }

        int vi = -1;
        if (volumeId != -1)
        {
            ImmutableArray<DocumentVolume> volumes = state.Objects[oi].Volumes;
            for (int i = 0; i < volumes.Length; i++)
            {
                if (volumeId >= 0 && volumes[i].Id == (ulong)volumeId)
                {
                    vi = i;
                }
            }

            if (vi < 0)
            {
                return Fail(Invalid, "Unknown part of the project object");
            }
        }

        if (config.ValueKind != JsonValueKind.Object)
        {
            return Fail(ConfigInvalid, "Object configuration must be a JSON object");
        }

        SessionConfig global = ProjectLoad.WithLayer(state.Config, facts.GlobalOverrides, out _) ?? state.Config;
        SessionOutcome r = ObjectConfigEdit.Apply(state with { Config = global }, oi, vi, config);
        if (!r.Succeeded || r.State is not { } patched)
        {
            return Fail(r.ErrorCode, r.Message);
        }

        return new ProjectEditOutcome(SessionOutcome.Success, null, state with { Objects = patched.Objects }, facts);
    }

    // ---- project-filament-preset ----

    /// <summary>
    /// 一个槽换耗材预设（Orca PresetBundle::set_filament_preset）：槽取该预设的值（颜色、映射、对象耗材不动）；<paramref name="keepEdits"/> 为 false 时编辑层在该槽的耗材值退回预设值；
    /// <paramref name="autoFlush"/> 且编辑层没有冲刷矩阵时重算该槽冲刷量。不跑按喷嘴换耗材（原版 set_filament_preset 也不跑）。<paramref name="userPresetDirectory"/> 非
    /// null 时也可选该目录的用户耗材预设：与系统预设同名的以系统预设为准；选中的那份进工程的用户预设快照（同名的换成目录里的新内容），以后的重组都用快照、不重读目录。为 null 时只找系统预设与快照里已有的用户预设。
    /// </summary>
    public static ProjectEditOutcome FilamentPreset(DocumentState state, ProjectFacts facts, PresetLibrary library, int slot, string preset, string? userPresetDirectory,
        bool keepEdits, bool autoFlush, string? flushDataDir)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(preset);
        if (!facts.ConfigurationSupported || !facts.HasProjectSettings || state.Presets?.Sources is not { } sources)
        {
            return Fail(Unsupported, "Project presets were not restored; slot presets cannot be changed");
        }

        int slots = sources.Request.Filaments.Count;
        if (slot < 0 || slot >= slots)
        {
            return Fail(Invalid, "slot " + slot.ToString(CultureInfo.InvariantCulture) + " outside 0.." + (slots - 1).ToString(CultureInfo.InvariantCulture));
        }

        if (Vendor(library, sources.Request.Vendor, out ProjectEditOutcome? vendorFailure) is not { } systemVendor)
        {
            return vendorFailure!;
        }

        // 用户耗材预设：系统预设（含 renamed_from 旧名）能解析的名字不读目录；需按变体列对位的回 Unsupported（同 select-presets）。
        IReadOnlyList<ResolvedPreset> snapshot = sources.UserOverlay;
        if (userPresetDirectory is not null && systemVendor.Tree.Find(PresetCategory.Filament, preset) is null)
        {
            var unmapped = new HashSet<(PresetCategory Category, string Name)>();
            IReadOnlyList<ResolvedPreset> overlay;
            try
            {
                overlay = systemVendor.UserPresetOverlay(userPresetDirectory, unmapped);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Fail(ConfigInvalid, e.Message);
            }

            if (unmapped.Contains((PresetCategory.Filament, preset)))
            {
                return Fail(Unsupported, "This user printer or filament preset needs per-variant column mapping, which SliceCore does not do yet.");
            }

            // 给了目录时以目录为准：目录里没有这个名字（删了、改名了）回"不存在"，不退回快照里的旧值。
            if (!overlay.Any(u => u.Category == PresetCategory.Filament && string.Equals(u.Name, preset, StringComparison.Ordinal)))
            {
                return Fail(ConfigInvalid, "Filament preset does not exist in the project: " + preset);
            }

            foreach (ResolvedPreset u in overlay)
            {
                if (u.Category == PresetCategory.Filament && string.Equals(u.Name, preset, StringComparison.Ordinal))
                {
                    // 同名重选取目录里的新内容：快照按名字一份，用这个名字的各槽随之取新值。
                    var replaced = new List<ResolvedPreset>(snapshot.Count + 1);
                    foreach (ResolvedPreset old in snapshot)
                    {
                        if (!(old.Category == PresetCategory.Filament && string.Equals(old.Name, preset, StringComparison.Ordinal)))
                        {
                            replaced.Add(old);
                        }
                    }

                    replaced.Add(u);
                    snapshot = replaced;
                    break;
                }
            }
        }

        VendorPresets vendor = systemVendor.With(snapshot);
        var diagnostics = new ConfigDiagnostics();
        if (vendor.Tree.Find(PresetCategory.Filament, preset) is not { Instantiable: true } filament)
        {
            return Fail(ConfigInvalid, "Filament preset does not exist in the project: " + preset);
        }

        if (!PresetCompatibility.WithPrinter(filament, sources.Printer, printerIsSystem: true, PresetConditions.Evaluator, diagnostics).Compatible)
        {
            return Fail(ConfigInvalid, "Filament preset is not compatible with the project printer: " + preset);
        }

        // 各槽当前的预设（按喷嘴换过之后的名字），该槽换成新预设、丢掉工程里对旧预设的改动；不再按喷嘴换。
        List<string> names = SlotNames(sources);
        names[slot] = filament.Name;
        var overrides = new List<IReadOnlyDictionary<string, string>?>(slots);
        for (int i = 0; i < slots; i++)
        {
            overrides.Add(i != slot && sources.Request.FilamentOverrides is { } fos && i < fos.Count ? fos[i] : null);
        }

        PresetSelectionRequest request = sources.Request with
        {
            Filaments = names,
            FilamentOverrides = overrides,
            FilamentSlotOrigins = null,
            ProjectOverrides = null,
            NozzleFilamentEnabled = false,
        };

        bool flushSlot = autoFlush && !facts.GlobalOverrides.ContainsKey(FlushKey);
        SessionConfig? Post(SessionConfig composed, out string? problem)
        {
            problem = null;
            if (!flushSlot)
            {
                return composed;
            }

            // 原版按带编辑层的有效配置（keepEdits 为 false 时先退回该槽）算该槽的冲刷量，写回不带层的组合矩阵。
            ImmutableSortedDictionary<string, string> surviving = keepEdits ? facts.GlobalOverrides : DropLayerSlot(facts.GlobalOverrides, composed, slot);
            if (ProjectLoad.WithLayer(composed, surviving, out problem) is not { } effective)
            {
                return null;
            }

            if (!NativeOptionCodec.TryGetItems("filament_colour", effective.TryGet("filament_colour", out string ec) ? ec : string.Empty, out string[] effectiveColours))
            {
                return composed;
            }

            var origins = new List<int>(effectiveColours.Length);
            for (int i = 0; i < effectiveColours.Length; i++)
            {
                origins.Add(i == slot ? -1 : i);
            }

            if (PresetSelection.RecomputeFlush(effective, origins, effectiveColours, flushDataDir, out problem) is not { } flushed)
            {
                return problem is null ? composed : null;
            }

            return flushed.TryGet(FlushKey, out string matrix) && composed.TryGet(FlushKey, out string old)
                && NativeOptionCodec.TryGetItems(FlushKey, old, out string[] oldCells) && NativeOptionCodec.TryGetItems(FlushKey, matrix, out string[] newCells)
                && oldCells.Length == newCells.Length
                ? composed.With(FlushKey, matrix)
                : composed;
        }

        if (Recompose(state, facts, request, sources.Request.NozzleFilamentEnabled, vendor, snapshot, flushDataDir, Post, out DocumentState? next, out ProjectFacts? nextFacts,
                out ProjectEditOutcome? failure) is false)
        {
            return failure!;
        }

        if (!keepEdits && !next!.Plates.IsEmpty)
        {
            if (ProjectLoad.Effective(next, nextFacts!, next.Plates[0], out _, out string? p0, DocumentState.EmptySettings) is not { } composedNoLayer)
            {
                return Fail(ConfigInvalid, p0);
            }

            nextFacts = nextFacts! with { GlobalOverrides = DropLayerSlot(nextFacts.GlobalOverrides, composedNoLayer, slot) };
        }

        DocumentState recomposed = next!;
        nextFacts = nextFacts! with { GlobalConfig = PatchSavedConfig(facts.GlobalConfig, Secure(state), Secure(recomposed), UserSlots(recomposed)) };
        if (ValidationProblem(recomposed, nextFacts) is { } problem)
        {
            return Fail(ConfigInvalid, problem);
        }

        return new ProjectEditOutcome(SessionOutcome.Success, null, recomposed, nextFacts);
    }

    // ---- project-process-preset ----

    /// <summary>
    /// 打开的工程换整套工艺预设（Orca Tab::select_preset 工艺分支）：在编工艺有改动时先经 UnsavedChangesDialog 选"转移 / 丢弃"，再选新预设；与换打印机同一套重组（
    /// <see cref="PrinterSet"/>），打印机与各槽耗材不动。<paramref name="transfer"/> 为 false 时编辑层去掉工艺键（丢弃），为 true 时编辑层原样留着、落在新预设上（转移）；盘配置与对象配置不动。新
    /// 工艺为系统预设，或 <paramref name="userPresetDirectory"/> 里的用户工艺预设；须与工程打印机兼容。
    /// </summary>
    public static ProjectEditOutcome ProcessPreset(DocumentState state, ProjectFacts facts, PresetLibrary library, string process, string? userPresetDirectory, bool transfer,
        string? flushDataDir)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(process);
        if (!facts.ConfigurationSupported || !facts.HasProjectSettings || state.Plates.IsEmpty || state.Presets?.Sources is not { } sources)
        {
            return Fail(Unsupported, "Project presets were not restored; the process preset cannot be changed");
        }

        if (ProjectVendor(library, sources, out ProjectEditOutcome? vendorFailure) is not { } vendor)
        {
            return vendorFailure!;
        }

        // 系统工艺优先（同名的用户预设被遮住，同 select-presets）；否则在用户目录里找。
        ResolvedPreset? chosen = vendor.Tree.Find(PresetCategory.Process, process) is { Instantiable: true } system ? system : null;
        string? directory = null;
        if (chosen is null && userPresetDirectory is not null)
        {
            UserPreset? user;
            try
            {
                user = UserPresets.Load(vendor, userPresetDirectory).Processes.FirstOrDefault(u => string.Equals(u.Preset.Name, process, StringComparison.Ordinal));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Fail(ConfigInvalid, e.Message);
            }

            if (user is { NeedsColumnMapping: true })
            {
                return Fail(Unsupported, "This user process preset needs per-head column mapping, which SliceCore does not do yet.");
            }

            chosen = user?.Preset;
            directory = userPresetDirectory;
        }

        if (chosen is null)
        {
            return Fail(ConfigInvalid, "Process preset does not exist in the project: " + process);
        }

        var diagnostics = new ConfigDiagnostics();
        if (!PresetCompatibility.WithPrinter(chosen, sources.Printer, printerIsSystem: true, PresetConditions.Evaluator, diagnostics).Compatible)
        {
            return Fail(ConfigInvalid, "Process preset is not compatible with the project printer: " + process);
        }

        // 工程内嵌工艺的名字只在仍选它的父预设时沿用：换了工艺就不再照内嵌名写 print_settings_id（ProjectIdentity 照所选预设写）。
        ProjectPresetNames? names = sources.Request.ProjectNames is { } pn ? pn with { Process = string.Empty, ProcessParent = string.Empty, ProcessInherits = string.Empty } : null;
        PresetSelectionRequest request = sources.Request with
        {
            Process = chosen.Name,
            ProcessOverrides = null,
            Filaments = SlotNames(sources),
            FilamentSlotOrigins = null,
            ProjectOverrides = null,
            NozzleFilamentEnabled = false,
            UserPresetDirectory = directory ?? sources.Request.UserPresetDirectory,
            ProjectNames = names,
        };
        if (Recompose(state, facts, request, sources.Request.NozzleFilamentEnabled, vendor, sources.UserOverlay, flushDataDir, null, out DocumentState? next,
                out ProjectFacts? nextFacts, out ProjectEditOutcome? failure) is false)
        {
            return failure!;
        }

        ImmutableSortedDictionary<string, string> layer = facts.GlobalOverrides;
        if (!transfer)
        {
            ImmutableSortedDictionary<string, string>.Builder dropped = layer.ToBuilder();
            foreach (string key in layer.Keys)
            {
                if (HasPresetType(key, "print"))
                {
                    dropped.Remove(key);
                }
            }

            layer = dropped.ToImmutable();
        }

        nextFacts = nextFacts! with { GlobalOverrides = layer, GlobalConfig = PatchSavedConfig(facts.GlobalConfig, Secure(state), Secure(next!), UserSlots(next!)) };
        if (ValidationProblem(next!, nextFacts) is { } problem)
        {
            return Fail(ConfigInvalid, problem);
        }

        return new ProjectEditOutcome(SessionOutcome.Success, null, next, nextFacts);
    }

    // ---- synchronize（设备配方同步）----

    /// <summary>同步的四个工程键：写进全局编辑层、从各盘配置删去。</summary>
    private static readonly string[] MixedSyncKeys = ["filament_colour", "mixed_filament_definitions", "filament_map", "filament_volume_map"];

    /// <summary>
    /// 工程的设备配方同步（RC2 bridge_mixed_sync_project / bridge_mixed_sync_bundle）：四个槽换成给定的耗材预设（与换耗材预设同一套重组；工程里对旧预设的改动丢掉），工程颜色、配方定义、映射 1–4、体积
    /// 映射 0；编辑层与各盘配置在四个槽上的耗材值退回新组合的值，四个工程键写进编辑层、从各盘配置删去；文件配置按组合前后的差别改。调用方已查过槽数为 4 与同步字段。失败文字照原生（<c>std::invalid_argument</c> →
    /// InvalidArgument）。
    /// </summary>
    internal static ProjectEditOutcome MixedSync(DocumentState state, ProjectFacts facts, PresetLibrary library, IReadOnlyList<string> presets, IReadOnlyList<string> colors,
        string definitions, string? flushDataDir)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(library);
        if (state.Presets?.Sources is not { } sources)
        {
            return Fail(Invalid, "Device mixing requires four fixed physical source slots");
        }

        int nozzles = state.Config.TryGet("nozzle_diameter", out string nd) && NativeOptionCodec.TryGetItems("nozzle_diameter", nd, out string[] n) ? n.Length : 0;
        if (presets.Count != 4 || colors.Count != 4 || nozzles != 4 || Encoding.UTF8.GetByteCount(definitions) > 262144)
        {
            return Fail(Invalid, "Device recipes require four physical U1 nozzles and bounded definitions");
        }

        if (ProjectVendor(library, sources, out ProjectEditOutcome? vendorFailure) is not { } vendor)
        {
            return vendorFailure!;
        }

        var diagnostics = new ConfigDiagnostics();
        for (int i = 0; i < 4; i++)
        {
            if (vendor.Tree.Find(PresetCategory.Filament, presets[i]) is not { Instantiable: true } filament
                || !PresetCompatibility.WithPrinter(filament, sources.Printer, printerIsSystem: true, PresetConditions.Evaluator, diagnostics).Compatible
                || !SlicerNet.Core.Mixed.ColorDecomposeRecipe.HexToRgb(colors[i], out _))
            {
                return Fail(Invalid, "Device filament preset or color is invalid for this printer");
            }
        }

        // 工程配置换颜色与配方定义；冲刷矩阵照旧（原版同步不重算冲刷量）。
        var project = sources.Request.ProjectOverrides is { } po ? new Dictionary<string, string>(po, StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal);
        project["filament_colour"] = NativeOptionCodec.BuildVector("filament_colour", colors);
        project["mixed_filament_definitions"] = NativeOptionCodec.BuildVector("mixed_filament_definitions", [definitions]);
        if (state.Config.TryGet(FlushKey, out string flush))
        {
            project[FlushKey] = flush;
        }

        PresetSelectionRequest request = sources.Request with
        {
            Filaments = [.. presets],
            FilamentMaps = [1, 2, 3, 4],
            FilamentVolumeMaps = [0, 0, 0, 0],
            FilamentOverrides = null,
            FilamentSlotOrigins = null,
            ProjectOverrides = project,
        };

        // 各盘的四个工程键在同步后删去（盘映射随之为 1–4），按删后的盘重组；退回槽值时用删前的第一块盘配置。
        var stripped = ImmutableArray.CreateBuilder<DocumentPlate>(state.Plates.Length);
        foreach (DocumentPlate plate in state.Plates)
        {
            stripped.Add(plate with { Config = plate.Config.RemoveRange(MixedSyncKeys) });
        }

        DocumentState strippedState = state with { Plates = stripped.MoveToImmutable() };
        if (Recompose(strippedState, facts, request, sources.Request.NozzleFilamentEnabled, vendor, sources.UserOverlay, flushDataDir, null, out DocumentState? next,
                out ProjectFacts? nextFacts, out ProjectEditOutcome? failure) is false)
        {
            return failure!;
        }

        ImmutableSortedDictionary<string, string> layer = facts.GlobalOverrides;
        var plates = state.Plates.ToBuilder();
        if (!state.Plates.IsEmpty)
        {
            if (ProjectLoad.Effective(next! with { Plates = state.Plates }, nextFacts!, state.Plates[0], out _, out string? p0, DocumentState.EmptySettings) is not { } composed)
            {
                return Fail(ConfigInvalid, p0);
            }

            for (int slot = 0; slot < 4; slot++)
            {
                layer = DropLayerSlot(layer, composed, slot);
                for (int k = 0; k < plates.Count; k++)
                {
                    plates[k] = plates[k] with { Config = DropLayerSlot(plates[k].Config, composed, slot) };
                }
            }
        }

        ImmutableSortedDictionary<string, string>.Builder edited = layer.ToBuilder();
        foreach (string key in MixedSyncKeys)
        {
            edited[key] = key switch
            {
                "filament_colour" => project["filament_colour"],
                "mixed_filament_definitions" => project["mixed_filament_definitions"],
                "filament_map" => NativeOptionCodec.BuildVector("filament_map", ["1", "2", "3", "4"]),
                _ => NativeOptionCodec.BuildVector("filament_volume_map", ["0", "0", "0", "0"]),
            };
        }

        for (int k = 0; k < plates.Count; k++)
        {
            plates[k] = plates[k] with { Config = plates[k].Config.RemoveRange(MixedSyncKeys) };
        }

        DocumentState result = next! with { Plates = plates.ToImmutable() };
        ProjectFacts resultFacts = nextFacts! with
        {
            GlobalOverrides = edited.ToImmutable(),
            GlobalConfig = PatchSavedConfig(facts.GlobalConfig, Secure(state), Secure(next), UserSlots(next)),
        };
        return new ProjectEditOutcome(SessionOutcome.Success, null, result, resultFacts);
    }

    // ---- printer ----

    /// <summary>换打印机的计划：组合好的候选与原版的预览对象。</summary>
    private sealed record PrinterPlan(DocumentState Next, ProjectFacts NextFacts, byte[] Preview, bool NozzleChange, bool ProcessReplaced, bool[] SlotReplaced,
        bool BedChanged);

    /// <summary>换打印机会改什么（不改状态）；成功时 <paramref name="preview"/> 为原版的预览 JSON。</summary>
    public static ProjectEditOutcome PrinterPreview(DocumentState state, ProjectFacts facts, PresetLibrary library, string printer, string? flushDataDir, out byte[]? preview)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(printer);
        preview = null;
        if (PlanPrinter(state, facts, library, printer, keepEdited: false, rejectNozzleChange: false, flushDataDir, out ProjectEditOutcome? failure) is not { } plan)
        {
            return failure!;
        }

        preview = plan.Preview;
        return new ProjectEditOutcome(SessionOutcome.Success, null);
    }

    /// <summary>换打印机（Orca Tab::select_preset 打印机分支）：喷嘴数不同拒绝；编辑层去掉打印机键，工艺被换且不转移时去掉工艺键，板型变了时去掉板型；不转移时被换的槽在编辑层里的值退回预设值。</summary>
    public static ProjectEditOutcome PrinterSet(DocumentState state, ProjectFacts facts, PresetLibrary library, string printer, bool transfer, string? flushDataDir)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(printer);
        if (PlanPrinter(state, facts, library, printer, transfer, rejectNozzleChange: true, flushDataDir, out ProjectEditOutcome? failure) is not { } plan)
        {
            return failure!;
        }

        if (plan.NozzleChange)
        {
            return Fail(Unsupported, "A printer with another nozzle count is not supported in a project");
        }

        ImmutableSortedDictionary<string, string>.Builder layer = facts.GlobalOverrides.ToBuilder();
        foreach (string key in facts.GlobalOverrides.Keys)
        {
            if (HasPresetType(key, "printer") || (plan.ProcessReplaced && !transfer && HasPresetType(key, "print")))
            {
                layer.Remove(key);
            }
        }

        if (plan.BedChanged)
        {
            layer.Remove(BedKey);
        }

        DocumentState next = plan.Next;
        ImmutableSortedDictionary<string, string> edited = layer.ToImmutable();
        if (!transfer && !next.Plates.IsEmpty)
        {
            if (ProjectLoad.Effective(next, plan.NextFacts, next.Plates[0], out _, out string? p0, DocumentState.EmptySettings) is not { } composedNoLayer)
            {
                return Fail(ConfigInvalid, p0);
            }

            for (int i = 0; i < plan.SlotReplaced.Length; i++)
            {
                if (plan.SlotReplaced[i])
                {
                    edited = DropLayerSlot(edited, composedNoLayer, i);
                }
            }
        }

        // 换机重新选中打印机（原版 select_preset_by_name + update_compatible），克隆丢掉的每头工艺来源随之恢复（BundleCloned 清掉）。
        ProjectFacts nextFacts = plan.NextFacts with
        {
            GlobalOverrides = edited, GlobalConfig = PatchSavedConfig(facts.GlobalConfig, Secure(state), Secure(next), UserSlots(next)), BundleCloned = false,
        };
        if (ValidationProblem(next, nextFacts) is { } problem)
        {
            return Fail(ConfigInvalid, problem);
        }

        return new ProjectEditOutcome(SessionOutcome.Success, null, next, nextFacts);
    }

    private static PrinterPlan? PlanPrinter(DocumentState state, ProjectFacts facts, PresetLibrary library, string printer, bool keepEdited, bool rejectNozzleChange, string? flushDataDir,
        out ProjectEditOutcome? failure)
    {
        failure = null;
        if (!facts.ConfigurationSupported || !facts.HasProjectSettings || state.Plates.IsEmpty || state.Presets?.Sources is not { } sources)
        {
            failure = Fail(Unsupported, "Project presets were not restored; the printer cannot be changed");
            return null;
        }

        if (ProjectVendor(library, sources, out failure) is not { } vendor)
        {
            return null;
        }

        if (vendor.Tree.Find(PresetCategory.Machine, printer) is not { Instantiable: true } target)
        {
            failure = Fail(ConfigInvalid, "Printer preset does not exist in the project: " + printer);
            return null;
        }

        DocumentPlate first = state.Plates[0];
        if (ProjectLoad.Effective(state, facts, first, out _, out string? noLayerProblem, DocumentState.EmptySettings) is not { } composed
            || ProjectLoad.Effective(state, facts, first, out _, out noLayerProblem) is not { } editedFirst)
        {
            failure = Fail(ConfigInvalid, noLayerProblem);
            return null;
        }

        int Nozzles(SessionConfig c) => c.TryGet("nozzle_diameter", out string t) && NativeOptionCodec.TryGetItems("nozzle_diameter", t, out string[] items) ? items.Length : 1;
        bool nozzleChange = Nozzles(composed) != Math.Max(1, VendorPresets.Count(target, "nozzle_diameter"));
        if (nozzleChange && rejectNozzleChange)
        {
            // 换机提交在组合之前拒绝喷嘴数不同：旧的头映射对新打印机可能越界。
            failure = Fail(Unsupported, "A printer with another nozzle count is not supported in a project");
            return null;
        }


        ImmutableSortedDictionary<string, string> layer = facts.GlobalOverrides;
        string oldPrinter = sources.Printer.Name;
        ResolvedPreset oldProcessPreset = sources.Process;
        string oldProcess = oldProcessPreset.Name;
        List<string> oldFilaments = SlotNames(sources);

        // 预览报的是工程里选中的预设名：工程内嵌预设以其名字选中（原版 load_project_embedded_presets 后的 bundle 选择）。
        ProjectPresetNames? shown = sources.Request.ProjectNames;
        string shownProcess = shown is not null && shown.ProcessParent == oldProcess ? shown.Process : oldProcess;
        string ShownFilament(int i) =>
            shown is not null && i < shown.Filaments.Count && i < shown.FilamentParents.Count && shown.FilamentParents[i] == oldFilaments[i] ? shown.Filaments[i] : oldFilaments[i];
        bool processEdited = false;
        foreach (string key in layer.Keys)
        {
            processEdited |= HasPresetType(key, "print");
        }

        var diagnostics = new ConfigDiagnostics();
        bool Compatible(ResolvedPreset p) => PresetCompatibility.WithPrinter(p, target, printerIsSystem: true, PresetConditions.Evaluator, diagnostics).Compatible;
        bool processCompatible = Compatible(oldProcessPreset);
        string newProcess = processCompatible ? oldProcess : PreferredProcess(vendor, target, oldProcessPreset, sources.Request.Vendor == "Snapmaker") ?? oldProcess;

        // 槽名：目标为 Snapmaker U1 时保留（原版 remember_printer_config），再按喷嘴换耗材；转移改动时改过的槽保留原预设（DirtyKept）。
        var report = new List<NozzleFilamentTarget>();
        bool sameProcess = string.Equals(newProcess, oldProcess, StringComparison.Ordinal);
        bool samePrinter = string.Equals(printer, oldPrinter, StringComparison.Ordinal);
        PresetSelectionRequest phase1 = sources.Request with
        {
            Printer = target.Name,
            Process = newProcess,
            Filaments = oldFilaments,
            FilamentSlotOrigins = null,
            ProjectOverrides = null,
            // 喷嘴数不同（只在预览中走到）：旧的头映射对新打印机无意义，按缺省映射计划。
            FilamentMaps = nozzleChange ? null : sources.Request.FilamentMaps,
            FilamentVolumeMaps = nozzleChange ? null : sources.Request.FilamentVolumeMaps,
            PrinterOverrides = samePrinter ? sources.Request.PrinterOverrides : null,
            ProcessOverrides = sameProcess ? sources.Request.ProcessOverrides : null,
            NozzleKeep = keepEdited ? i => LayerEditsSlot(layer, composed, i, excludeProjectOptions: false) : null,
            NozzleReport = report,
        };

        string json = ProjectOpen.RequestJson(phase1);
        SessionOutcome planned = PresetSelection.Select(state, phase1, json, vendor, flushDataDir);
        if (!planned.Succeeded || planned.State?.Presets?.Sources is not { } plannedSources)
        {
            failure = Fail(planned.ErrorCode == SessionOutcome.Success ? ConfigInvalid : planned.ErrorCode, planned.Message);
            return null;
        }

        List<string> finalNames = SlotNames(plannedSources);
        var slotReplaced = new bool[oldFilaments.Count];
        var overrides = new List<IReadOnlyDictionary<string, string>?>(oldFilaments.Count);
        for (int i = 0; i < oldFilaments.Count; i++)
        {
            slotReplaced[i] = i >= finalNames.Count || !string.Equals(finalNames[i], oldFilaments[i], StringComparison.Ordinal);
            overrides.Add(!slotReplaced[i] && sources.Request.FilamentOverrides is { } fos && i < fos.Count ? fos[i] : null);
        }

        // 换了预设的槽不带工程里对旧预设的改动：按最后的槽名、不再按喷嘴换，重组一次。
        PresetSelectionRequest final = phase1 with { Filaments = finalNames, FilamentOverrides = overrides, NozzleKeep = null, NozzleReport = null, NozzleFilamentEnabled = false };
        if (Recompose(state, facts, final, sources.Request.NozzleFilamentEnabled, vendor, sources.UserOverlay, flushDataDir, null, out DocumentState? next, out ProjectFacts? nextFacts,
                out failure) is false)
        {
            return null;
        }

        // 板型：第一块盘看到的（编辑层算数）；换了打印机时为新打印机的缺省板型（已修正），盘自己有板型时用自己的。
        string oldPlate = editedFirst.TryGet(BedKey, out string ob) ? ob : string.Empty;
        string newPlate = oldPlate;
        if (!samePrinter)
        {
            newPlate = first.Config.TryGetValue(BedKey, out string? own) ? own : next!.Config.TryGet(BedKey, out string nb) ? nb : string.Empty;
        }

        var targetCfg = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["printer_model"] = VendorPresets.RawString(target, "printer_model"),
            ["support_multi_bed_types"] = VendorPresets.Text(target, "support_multi_bed_types") ?? string.Empty,
        };
        string[] plates = SessionConfigValidation.PlatesOf(targetCfg);

        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteStartObject("bedType");
            w.WriteString("from", oldPlate);
            w.WriteString("to", newPlate);
            w.WriteEndObject();
            w.WriteStartArray("bedTypes");
            foreach (DocumentPlate p in state.Plates)
            {
                if (p.Config.TryGetValue(BedKey, out string? value) && Array.IndexOf(plates, value) < 0)
                {
                    w.WriteStartObject();
                    w.WriteNumber("plateId", p.EntityId);
                    w.WriteString("value", value);
                    w.WriteEndObject();
                }
            }

            w.WriteEndArray();
            w.WriteStartArray("filaments");
            for (int i = 0; i < oldFilaments.Count; i++)
            {
                bool compatible = vendor.Tree.Find(PresetCategory.Filament, oldFilaments[i]) is { } f && Compatible(f);
                w.WriteStartObject();
                w.WriteBoolean("compatible", compatible);
                w.WriteBoolean("edited", LayerEditsSlot(layer, composed, i, excludeProjectOptions: false));
                w.WriteString("name", ShownFilament(i));
                if (sources.Request.NozzleFilamentEnabled && report.Find(t => t.Slot == i) is { } follow)
                {
                    w.WriteStartObject("nozzleFollow");
                    w.WriteNumber("headSize", HeadSize(target, follow.Head));
                    w.WriteString("reason", follow.Reason.ToString());
                    w.WriteString("to", follow.To);
                    w.WriteEndObject();
                }

                w.WriteString("replacement", i < finalNames.Count ? finalNames[i] : string.Empty);
                w.WriteNumber("slot", i);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteString("from", oldPrinter);
            w.WriteBoolean("nozzleCountChange", nozzleChange);
            w.WriteStartObject("process");
            w.WriteBoolean("compatible", processCompatible);
            w.WriteBoolean("edited", processEdited);
            w.WriteString("name", shownProcess);
            w.WriteString("replacement", sameProcess ? shownProcess : newProcess);
            w.WriteEndObject();
            w.WriteStartObject("slotCount");
            w.WriteNumber("from", oldFilaments.Count);
            w.WriteNumber("to", finalNames.Count);
            w.WriteEndObject();
            w.WriteString("to", printer);
            w.WriteEndObject();
        }

        return new PrinterPlan(next!, nextFacts!, buffer.WrittenSpan.ToArray(), nozzleChange, !sameProcess, slotReplaced, !string.Equals(oldPlate, newPlate, StringComparison.Ordinal));
    }

    /// <summary>
    /// 换打印机时的工艺〔Lix PreferedPrintProfileMatch〕：与新打印机兼容的可见系统工艺（名字序）中取第一个最高分：同 alias 最高；Snapmaker 打印机的 <c>default_print_profile</c> 次之；
    /// 其余 1（+1 为缺省名）+1（可见），层高相同时 ×10。没有时 null。
    /// </summary>
    private static string? PreferredProcess(VendorPresets vendor, ResolvedPreset printer, ResolvedPreset previous, bool defaultWins)
    {
        string alias = Alias(previous);
        double height = LayerHeight(previous);
        string defaultName = VendorPresets.RawString(printer, "default_print_profile");
        var candidates = new List<ResolvedPreset>();
        foreach (ResolvedPreset p in vendor.Processes)
        {
            if (p.Instantiable && vendor.CompatiblePrinters(p).Contains(printer.Name))
            {
                candidates.Add(p);
            }
        }

        SlicerNet.Core.Collections.StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(candidates),
            Comparer<ResolvedPreset>.Create((a, b) => string.CompareOrdinal(a.Name, b.Name)));
        string? best = null;
        int quality = -1;
        foreach (ResolvedPreset p in candidates)
        {
            int q;
            if (alias.Length > 0 && alias == Alias(p))
            {
                q = int.MaxValue;
            }
            else if (defaultWins && defaultName.Length > 0 && p.Name == defaultName)
            {
                q = int.MaxValue - 1;
            }
            else
            {
                q = (p.Name == defaultName ? 1 : 0) + 2;
                if (height > 0 && Math.Abs(LayerHeight(p) - height) < 0.0005)
                {
                    q *= 10;
                }
            }

            if (q > quality)
            {
                if (quality == int.MaxValue)
                {
                    break;
                }

                best = p.Name;
                quality = q;
            }
        }

        return best;
    }

    private static string Alias(ResolvedPreset p)
    {
        string alias = VendorPresets.RawString(p, "alias");
        if (alias.Length > 0)
        {
            return alias;
        }

        int at = p.Name.IndexOf('@', StringComparison.Ordinal);
        return at < 0 ? string.Empty : p.Name[..at].TrimEnd();
    }

    private static double LayerHeight(ResolvedPreset p) =>
        VendorPresets.Text(p, "layer_height") is { } t && double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;

    private static double HeadSize(ResolvedPreset printer, int head)
    {
        string[] sizes = VendorPresets.Text(printer, "nozzle_diameter") is { } t && NativeOptionCodec.TryGetItems("nozzle_diameter", t, out string[] items) ? items : [];
        return head >= 0 && head < sizes.Length && double.TryParse(sizes[head], NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0;
    }

    // ---------------------------------------------------------------- 共用

    /// <summary>每槽：编辑层是否改了该槽：耗材预设键在该槽的值与 <paramref name="composed"/> 不同（层里单值先展开到槽数）。</summary>
    internal static bool LayerEditsSlot(ImmutableSortedDictionary<string, string> layer, SessionConfig composed, int slot, bool excludeProjectOptions)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(composed);
        foreach ((string key, string text) in layer)
        {
            if (excludeProjectOptions && IsProjectOption(key))
            {
                continue;
            }

            if (SlotItems(key, text, composed, slot) is { } pair && !string.Equals(pair.Layer[slot], pair.Composed[slot], StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>编辑层里耗材预设键在该槽的值退回 <paramref name="composed"/> 的值（单值先展开）；整键与组合值相同时删键。</summary>
    internal static ImmutableSortedDictionary<string, string> DropLayerSlot(ImmutableSortedDictionary<string, string> layer, SessionConfig composed, int slot)
    {
        ImmutableSortedDictionary<string, string>.Builder b = layer.ToBuilder();
        foreach ((string key, string text) in layer)
        {
            if (SlotItems(key, text, composed, slot) is not { } pair)
            {
                continue;
            }

            string[] items = pair.Layer;
            items[slot] = pair.Composed[slot];
            bool same = true;
            for (int i = 0; i < items.Length; i++)
            {
                same &= string.Equals(items[i], pair.Composed[i], StringComparison.Ordinal);
            }

            if (same)
            {
                b.Remove(key);
            }
            else
            {
                b[key] = NativeOptionCodec.BuildVector(key, items);
            }
        }

        return b.ToImmutable();
    }

    /// <summary>耗材预设键在层里与组合结果里的各项（层里单值展开到组合项数）；不是耗材键、项数不合或槽越界时 null。</summary>
    private static (string[] Layer, string[] Composed)? SlotItems(string key, string text, SessionConfig composed, int slot)
    {
        if (!NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec) || !spec.IsVector || !SessionConfig.IsFilamentOption(spec)
            || !NativeOptionCodec.TryGetItems(key, text, out string[] mine) || !composed.TryGet(key, out string baseText)
            || !NativeOptionCodec.TryGetItems(key, baseText, out string[] theirs) || slot >= theirs.Length)
        {
            return null;
        }

        if (mine.Length == 1 && theirs.Length > 1)
        {
            string one = mine[0];
            mine = new string[theirs.Length];
            Array.Fill(mine, one);
        }

        return mine.Length == theirs.Length ? ((string[])mine.Clone(), theirs) : null;
    }

    private static bool IsProjectOption(string key)
    {
        foreach (string k in LixDefaults.ProjectOptionKeys)
        {
            if (k == key)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPresetType(string key, string type)
    {
        if (!NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec))
        {
            return false;
        }

        foreach (string t in spec.PresetTypes)
        {
            if (t == type)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 原版 <c>bundle.full_config_secure()</c> 的宽形式（<see cref="ProjectSave.FullConfigSecure"/>：变体列不展开，耗材按各自变体数拼接），值为规范写法；会话没有预设来源时退回有效配
    /// 置。
    /// </summary>
    private static Dictionary<string, string> Secure(DocumentState state)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ProjectSave.FullConfigSecure(state, out _, out _) is not { } wide)
        {
            foreach ((string key, string value) in state.Config.Entries)
            {
                map[key] = value;
            }

            return map;
        }

        foreach ((string key, ConfigValue v) in wide)
        {
            // 整键先写成行文本（字符串向量逐项加引号转义）再规范化；逐项规范化会把已编码的项再编码一层。
            string text = ConfigValueFactory.ToLineText(key, v);
            map[key] = NativeOptionCodec.TryCanonicalize(key, text, out string c, out _) ? c : text;
        }

        // 工程层（原版 bundle.project_config，自动冲刷等改写在这里）取会话的有效配置。
        foreach (string key in LixDefaults.ProjectOptionKeys)
        {
            if (state.Config.TryGet(key, out string value))
            {
                map[key] = value;
            }
        }

        return map;
    }

    /// <summary>文件配置按组合前后（<c>full_config_secure</c> 的宽形式）的差别改：变了的向量键在三边项数相同时只改变了的项，否则整键换成新值。</summary>
    /// <remarks>
    /// <paramref name="userSlots"/>：组合后是用户耗材预设的槽。重开时没有 inherits 的槽全取文件值、继承式槽列入的键取文件值，
    /// 所以这些槽的耗材键在文件里逐项取组合后的值（不只改组合前后不同的项：源文件里系统槽未列入差异记录的项可能与系统预设不同）。
    /// </remarks>
    private static ImmutableSortedDictionary<string, string> PatchSavedConfig(ImmutableSortedDictionary<string, string> saved, Dictionary<string, string> before,
        Dictionary<string, string> after, HashSet<int> userSlots)
    {
        ImmutableSortedDictionary<string, string>.Builder b = saved.ToBuilder();
        foreach (string key in SlotIdentityKeys)
        {
            PatchSlotIdentity(b, key, before.GetValueOrDefault(key), after.GetValueOrDefault(key));
        }

        foreach ((string key, string value) in after)
        {
            if (Array.IndexOf(SlotIdentityKeys, key) >= 0 || (before.TryGetValue(key, out string? old) && string.Equals(old, value, StringComparison.Ordinal)))
            {
                continue;
            }

            if (old is not null && NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec) && spec.IsVector
                && NativeOptionCodec.TryGetItems(key, old, out string[] a) && NativeOptionCodec.TryGetItems(key, value, out string[] n)
                && b.TryGetValue(key, out string? mine) && NativeOptionCodec.TryGetItems(key, mine, out string[] g) && a.Length == n.Length && g.Length == n.Length)
            {
                for (int i = 0; i < n.Length; i++)
                {
                    if (a[i] != n[i])
                    {
                        g[i] = n[i];
                    }
                }

                b[key] = NativeOptionCodec.BuildVector(key, g);
            }
            else
            {
                b[key] = value;
            }
        }

        if (userSlots.Count > 0)
        {
            PatchUserSlots(b, after, userSlots);
        }

        b.Remove(SessionConfig.CalibrationKey);
        return b.ToImmutable();
    }

    /// <summary>组合后是用户耗材预设的槽（从 0 起）。</summary>
    private static HashSet<int> UserSlots(DocumentState state)
    {
        var slots = new HashSet<int>();
        if (state.Presets?.Sources is { } sources)
        {
            for (int i = 0; i < sources.Filaments.Count; i++)
            {
                if (sources.Filaments[i].UserOrigin is not null)
                {
                    slots.Add(i);
                }
            }
        }

        return slots;
    }

    /// <summary>
    /// 用户耗材预设槽的耗材键（耗材预设类型、非工程级）与 <c>filament_ids</c> 在文件里逐项取 <paramref name="after"/> 的值：每耗材一项的键按槽号对位，按变体分列的键按
    /// <c>filament_self_index</c> 对位；项数对不上的键不动。
    /// </summary>
    private static void PatchUserSlots(ImmutableSortedDictionary<string, string>.Builder b, Dictionary<string, string> after, HashSet<int> userSlots)
    {
        int slots = after.TryGetValue("filament_settings_id", out string? ids) && NativeOptionCodec.TryGetItems("filament_settings_id", ids, out string[] names) ? names.Length : 0;
        string[] self = after.TryGetValue(ConfigTables.FilamentSelfIndex, out string? selfText)
            && NativeOptionCodec.TryGetItems(ConfigTables.FilamentSelfIndex, selfText, out string[] si) ? si : [];
        if (slots == 0)
        {
            return;
        }

        foreach ((string key, string value) in after)
        {
            if (Array.IndexOf(SlotIdentityKeys, key) >= 0 || (key != "filament_ids" && (!HasPresetType(key, "filament") || IsProjectOption(key)))
                || !NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec) || !spec.IsVector || !b.TryGetValue(key, out string? mine)
                || !NativeOptionCodec.TryGetItems(key, value, out string[] n) || !NativeOptionCodec.TryGetItems(key, mine, out string[] g) || g.Length != n.Length)
            {
                continue;
            }

            bool changed = false;
            for (int c = 0; c < n.Length; c++)
            {
                int slot = n.Length == slots ? c
                    : n.Length == self.Length && int.TryParse(self[c], NumberStyles.Integer, CultureInfo.InvariantCulture, out int one) ? one - 1
                    : -1;
                if (userSlots.Contains(slot) && g[c] != n[c])
                {
                    g[c] = n[c];
                    changed = true;
                }
            }

            if (changed)
            {
                b[key] = NativeOptionCodec.BuildVector(key, g);
            }
        }
    }

    /// <summary>只在有用户耗材预设槽时才出现在 <c>full_config_secure</c> 里的两个身份键：工艺、打印机与工程内嵌预设的项只在文件里，不能整键换掉。</summary>
    private static readonly string[] SlotIdentityKeys = ["inherits_group", "different_settings_to_system"];

    /// <summary>
    /// 身份键逐项改：一边没有该键时按另一边的项数取全空；改了的项在文件的该键与组合前后项数都相同时写进文件（文件没有该键时先建全空的），
    /// 项数不同（换了槽数等）时文件的该键不动。
    /// </summary>
    private static void PatchSlotIdentity(ImmutableSortedDictionary<string, string>.Builder b, string key, string? before, string? after)
    {
        if (string.Equals(before, after, StringComparison.Ordinal))
        {
            return;
        }

        string[]? a = before is null ? null : NativeOptionCodec.TryGetItems(key, before, out string[] x) ? x : null;
        string[]? n = after is null ? null : NativeOptionCodec.TryGetItems(key, after, out string[] y) ? y : null;
        if ((before is not null && a is null) || (after is not null && n is null))
        {
            return;
        }

        a ??= new string[n!.Length];
        n ??= new string[a.Length];
        Array.Fill(a, string.Empty, 0, before is null ? a.Length : 0);
        Array.Fill(n, string.Empty, 0, after is null ? n.Length : 0);
        if (a.Length != n.Length)
        {
            return;
        }

        string[] g;
        if (b.TryGetValue(key, out string? mine))
        {
            if (!NativeOptionCodec.TryGetItems(key, mine, out g) || g.Length != n.Length)
            {
                return;
            }
        }
        else
        {
            g = new string[n.Length];
            Array.Fill(g, string.Empty);
        }

        bool changed = false;
        for (int i = 0; i < n.Length; i++)
        {
            if (a[i] != n[i] && g[i] != n[i])
            {
                g[i] = n[i];
                changed = true;
            }
        }

        if (changed)
        {
            b[key] = NativeOptionCodec.BuildVector(key, g);
        }
    }

    /// <summary>
    /// 按 <paramref name="request"/> 重组（<see cref="PresetSelection.Select"/>：与工程打开同一套组合）：全局组合后可经 <paramref name="post"/> 再改一次（冲刷量），各盘按
    /// 自己的耗材映射另行组合（映射与全局相同时共用）。盘记录不变（换机型时不清盘映射，同原版）。记下的请求的按喷嘴换耗材开关还原为 <paramref name="nozzleFilamentEnabled"/>（打开时的开关）。
    /// <paramref name="vendor"/> 已叠上用户预设快照<paramref name="snapshot"/>；组合后快照只留各槽还在用的用户预设，记进选择来源。
    /// </summary>
    private static bool Recompose(DocumentState state, ProjectFacts facts, PresetSelectionRequest request, bool nozzleFilamentEnabled, VendorPresets vendor,
        IReadOnlyList<ResolvedPreset> snapshot, string? flushDataDir, PostCompose? post, out DocumentState? next, out ProjectFacts? nextFacts, out ProjectEditOutcome? failure)
    {
        next = null;
        nextFacts = null;
        failure = null;
        SessionOutcome global = PresetSelection.Select(state, request, ProjectOpen.RequestJson(request), vendor, flushDataDir);
        if (!global.Succeeded || global.State?.Presets is not { } presets)
        {
            failure = Fail(global.Succeeded ? ConfigInvalid : global.ErrorCode, global.Message);
            return false;
        }

        SessionConfig config = global.State.Config;
        if (post is not null)
        {
            if (post(config, out string? problem) is not { } posted)
            {
                failure = Fail(ConfigInvalid, problem);
                return false;
            }

            config = posted;
        }

        PresetSelectionRequest stored = (presets.Sources?.Request ?? request) with { NozzleFilamentEnabled = nozzleFilamentEnabled, NozzleKeep = null, NozzleReport = null };
        presets = presets with
        {
            RequestJson = ProjectOpen.RequestJson(stored),
            BaseLayer = config,
            Sources = presets.Sources is { } s ? s with { Request = stored, UserOverlay = InUse(snapshot, s.Filaments) } : null,
        };
        next = state with { Config = config, Presets = presets };

        ImmutableDictionary<ulong, ProjectPlatePlan>.Builder plans = facts.Plates.ToBuilder();
        foreach (DocumentPlate plate in state.Plates)
        {
            ProjectPlatePlan? old = facts.Plates.GetValueOrDefault(plate.EntityId);
            if (old is null)
            {
                continue;
            }

            if (!ProjectLoad.MapsDiffer(plate.Config, config))
            {
                plans[plate.EntityId] = old with { Composed = config, ResolvedJson = presets.ResolvedJson, ComposeError = null };
                continue;
            }

            Dictionary<string, string> map = Map(config.Overlay(plate.Config));
            PresetSelectionRequest own = request with
            {
                FilamentMaps = ProjectOpen.Ints(map, "filament_map", request.Filaments.Count),
                FilamentVolumeMaps = ProjectOpen.Ints(map, "filament_volume_map", request.Filaments.Count),
            };
            SessionOutcome composed = PresetSelection.Select(next with { Config = config.Overlay(plate.Config) }, own, ProjectOpen.RequestJson(own), vendor,
                flushDataDir);
            plans[plate.EntityId] = composed.Succeeded && composed.State is { } plateState
                ? old with { Composed = plateState.Config, ResolvedJson = plateState.Presets?.ResolvedJson, ComposeError = null }
                : old with { Composed = null, ResolvedJson = null, ComposeError = composed.Message ?? "Project plate configuration could not be composed" };
        }

        nextFacts = facts with { Plates = plans.ToImmutable() };
        return true;
    }

    private delegate SessionConfig? PostCompose(SessionConfig composed, out string? problem);

    /// <summary>各盘按编辑后的状态校验。</summary>
    private static string? ValidationProblem(DocumentState state, ProjectFacts facts)
    {
        foreach (DocumentPlate plate in state.Plates)
        {
            if (ProjectLoad.Effective(state, facts, plate, out _, out string? message) is not { } effective)
            {
                return message;
            }

            if (ModelPlateEdit.ValidatePlateSettings(effective.ExactMap.ToBuilder(), state.Objects, PlateObjects(state, plate)) is { } problem)
            {
                return problem;
            }
        }

        return null;
    }

    /// <summary>盘成员所在对象的下标（升序）。</summary>
    private static SortedSet<int> PlateObjects(DocumentState state, DocumentPlate plate)
    {
        var set = new SortedSet<int>();
        foreach ((ulong objectId, ulong _) in plate.Members ?? [])
        {
            for (int o = 0; o < state.Objects.Length; o++)
            {
                if (state.Objects[o].Id == objectId)
                {
                    set.Add(o);
                }
            }
        }

        return set;
    }

    /// <summary>各槽当前的预设名（按喷嘴换过之后；记下的耗材已补齐到头数，取前槽数个）。</summary>
    private static List<string> SlotNames(PresetSelectionSources sources)
    {
        int n = sources.Request.Filaments.Count;
        var names = new List<string>(n);
        for (int i = 0; i < n; i++)
        {
            names.Add(i < sources.Filaments.Count ? sources.Filaments[i].Name : sources.Request.Filaments[i]);
        }

        return names;
    }

    /// <summary>工程的厂商预设叠上用户预设快照（重组不重读用户目录）。</summary>
    private static VendorPresets? ProjectVendor(PresetLibrary library, PresetSelectionSources sources, out ProjectEditOutcome? failure) =>
        Vendor(library, sources.Request.Vendor, out failure)?.With(sources.UserOverlay);

    /// <summary>快照里各槽还在用的用户耗材预设（按名字；不再用到的去掉）。</summary>
    internal static IReadOnlyList<ResolvedPreset> InUse(IReadOnlyList<ResolvedPreset> snapshot, IReadOnlyList<ResolvedPreset> filaments)
    {
        if (snapshot.Count == 0)
        {
            return snapshot;
        }

        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (ResolvedPreset f in filaments)
        {
            used.Add(f.Name);
        }

        var kept = new List<ResolvedPreset>(snapshot.Count);
        foreach (ResolvedPreset p in snapshot)
        {
            if (p.Category == PresetCategory.Filament && used.Contains(p.Name))
            {
                kept.Add(p);
            }
        }

        return kept;
    }

    private static VendorPresets? Vendor(PresetLibrary library, string vendor, out ProjectEditOutcome? failure)
    {
        failure = null;
        try
        {
            return library.Vendor(vendor);
        }
        catch (PresetLibraryException e)
        {
            failure = Fail(ConfigInvalid, e.Message);
            return null;
        }
    }

    private static int FileIndex(ProjectFacts facts, DocumentPlate plate) => facts.Plates.TryGetValue(plate.EntityId, out ProjectPlatePlan? p) ? p.FileIndex : 0;

    private static Dictionary<string, string> Map(SessionConfig config)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in config.Entries)
        {
            map[kv.Key] = kv.Value;
        }

        return map;
    }

    private static ProjectEditOutcome Fail(string code, string? message) => ProjectEditOutcome.Fail(code, message);
}
