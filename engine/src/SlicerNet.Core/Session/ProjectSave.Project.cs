using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using SlicerNet.Core.Config;
using SlicerNet.Core.Mdl.ThreeMf.Write;

namespace SlicerNet.Core.Session;

/// <summary>project-save 的结果：<see cref="ErrorCode"/> 为 Success 或原版的错误码，<see cref="Message"/> 为原版文字（成功为 null）。</summary>
public sealed record ProjectSaveOutcome(string ErrorCode, string? Message);

/// <summary>工程模式的保存（<c>project-save</c>）：权威会话照原样写成工程 3MF。写出器与模型模式相同（<see
/// cref="ThreeMfPackageWriter"/>），差别只在：盘与成员照存储的成员表、盘图跟着盘记录、源包的内嵌预设照拷、工程配置在预设不可重建时照源包拷贝；
/// 写好的临时文件以工程载入（<see cref="ProjectLoad.Run"/>，同样的开关）重开，盘数、模型、各盘成员与各盘有效配置都与会话相同才换上目标。会话与修订号不变。</summary>
public static partial class ProjectSave
{
    /// <summary>重开比较时不比的键（照原版 model_save_ignored_keys，加 model_save_config_difference 加的两个）。</summary>
    private static readonly string[] ReopenIgnored =
        ["different_settings_to_system", "print_extruder_override", "print_extruder_value_nozzle", CalibrationKey, "inherits_group", "filament_settings_id"];

    /// <summary>空值可在重开后缺省的预设元数据。</summary>
    private static readonly string[] OptionalPresetMetadata =
        ["compatible_prints", "compatible_prints_condition", "compatible_printers", "compatible_printers_condition", "inherits"];

    /// <summary>
    /// 保存 <paramref name="authority"/> 的当前会话到 <paramref name="target"/>。调用方已做载荷、绑定与受保护输入的检查，且占着长操作槽
    /// （会话在此期间不会被别的命令提交）。判定次序与文字照原版。<paramref name="colourSource"/> 为应用给的颜色来源（null 时沿用源包的）。
    /// </summary>
    public static ProjectSaveOutcome SaveProject(ProjectAuthority authority, string target, bool overwrite, ColourSource? colourSource, PresetLibrary library,
        GeneratorIdentity generator, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(generator);

        if (!Path.IsPathFullyQualified(target) || !string.Equals(Path.GetExtension(target), ".3mf", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(target).Length <= 4)
        {
            return new("InvalidArgument", "Save path must be an absolute .3mf file path");
        }

        if (!Directory.Exists(Path.GetDirectoryName(target)))
        {
            return new("IoError", "Save folder does not exist");
        }

        // 目标已存在（文件、目录或链接）不先拒：照原版到最后改名（File.Move）时才失败，见写出处。

        DocumentState state = authority.Session.Current;
        ProjectFacts facts = authority.Facts;
        if (state.Plates.IsEmpty || state.Objects.IsEmpty)
        {
            return new("ImportFailed", "Project has no plate or object to save");
        }

        if (!facts.MembershipVerified)
        {
            return new("Unsupported", "Project plate membership could not be recovered; it cannot be saved without losing plates");
        }

        if (BuildWritePlan(authority, colourSource, library, generator, out ProjectSaveOutcome? refusal) is not { } plan)
        {
            return refusal!;
        }

        string? difference = null;
        bool verified = false;
        try
        {
            ThreeMfPackageWriter.Write(state, generator, target, plan.Table, temp =>
            {
                difference = VerifyProject(temp, state, plan.Facts, library, cancel);
                verified = difference is null;
                return verified;
            }, overwrite, true, System.IO.Compression.CompressionLevel.Optimal, CancellationToken.None); // 用户保存：Optimal；写出本身不取消（校验回调里另查令牌）
        }
        catch (ThreeMfWriteException e)
        {
            // 源包颜色来源不合同应用 Worker 回 Unsupported（ProjectColourTransfer.Save）。
            return plan.Colour?.Problem is not null ? new("Unsupported", plan.Colour.Problem)
                : difference is not null ? new(MemoryCheck.IsMemoryText(difference) ? "Unsupported" : "InternalError", difference) // 读回时内存不够：同其他命令回 Unsupported
                // 改名失败（目标已存在且不覆盖等）：原版原生层存到应用的暂存文件（改名不会失败），再由应用 File.Move(stage, target, overwrite) 换上，回其 .NET 异常原文。
                : verified ? new("IoError", MoveFailureMessage(e.InnerException ?? e, target))
                : new("IoError", "Native 3MF writer failed");
        }

        return new(SessionOutcome.Success, null);
    }

    /// <summary>project-save 与工程全量保存共用的写出计划：会话、事实、部件策略表与颜色来源部件。</summary>
    internal sealed record ProjectWritePlan(DocumentState State, ProjectFacts Facts, PartPolicyTable Table, ColourSourceParts? Colour);

    /// <summary>由权威的当前会话组写出计划（project-save 与全量保存同用）。拒绝时返回 null，<paramref name="refusal"/> 为码与文字。<paramref name="colourTransfer"/> 为
    /// false 时不写颜色来源条目（全量保存没有应用 Worker 的外包层）。<c>Metadata/filament_sequence.json</c> 照原版恒写，排在策略表最前（先认领）。</summary>
    internal static ProjectWritePlan? BuildWritePlan(ProjectAuthority authority, ColourSource? colourSource, PresetLibrary library, GeneratorIdentity generator,
        out ProjectSaveOutcome? refusal, bool colourTransfer = true, bool keepPlateImages = false)
    {
        refusal = null;
        DocumentState state = authority.Session.Current;
        ProjectFacts facts = authority.Facts;
        // 工程配置：原版写载入时的全局配置（工作流、换预设等对它的改动已记在 Facts.GlobalConfig），有全局编辑层（Facts.GlobalOverrides）时把编辑存进去：
        // 按模型模式存法由选择重组带编辑层的配置；文件没有工程配置时照原版写编辑层本身。
        byte[]? settings = null;
        ImmutableSortedDictionary<string, string> layer = facts.ConfigurationSupported ? facts.GlobalOverrides : DocumentState.EmptySettings;
        // 打开时"自动生成混色渐变"开着：照原版把全部混色行（含没动过的自动行）写进工程配置（D-MIX-008 §4）。写出与重开核对用加了它的事实，会话不变。
        facts = WithAutoRows(state, facts, ref layer);
        if (facts.HasProjectSettings || layer.Count > 0)
        {
            if (layer.Count > 0 && facts.HasProjectSettings && state.Presets?.Sources is { } sources)
            {
                VendorPresets vendor;
                try
                {
                    vendor = library.Vendor(sources.Request.Vendor);
                }
                catch (PresetLibraryException e)
                {
                    refusal = new("ConfigurationInvalid", e.Message);
                    return null;
                }

                if (ProjectLoad.WithLayer(state.Config, layer, out string? layerProblem) is not { } layered)
                {
                    refusal = new("ConfigurationInvalid", layerProblem);
                    return null;
                }

                if (ProjectSettings(state with { Config = layered }, vendor, generator.OrcaFormatVersion, out string? code, out string? message) is not { } bytes)
                {
                    refusal = new(code!, message);
                    return null;
                }

                settings = bytes;
            }
            else if (layer.Count > 0 && !facts.HasProjectSettings)
            {
                var saved = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, string> kv in layer)
                {
                    if (kv.Key != CalibrationKey && !U1tcoSwitches.IsRetired(kv.Key))
                    {
                        saved[kv.Key] = Value(kv.Key, NativeOptionCodec.TryCanonicalize(kv.Key, kv.Value, out string canonical, out _) ? canonical : kv.Value);
                    }
                }

                settings = Json(saved, generator.OrcaFormatVersion);
            }
            else
            {
                try
                {
                    settings = FileSettings(facts, generator.OrcaFormatVersion);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    refusal = new("IoError", "Native 3MF writer failed");
                    return null;
                }
            }
        }

        // 盘图跟着盘记录（载入时的 thumbnail_file）；工作流新加的盘没有图。全量保存另照写盘的无光图、顶视图、拾取图（按源包中该盘的序号取）。
        var pictures = new Dictionary<int, string>();
        Dictionary<int, int>? images = keepPlateImages ? [] : null;
        for (int i = 0; i < state.Plates.Length; i++)
        {
            if (facts.Plates.TryGetValue(state.Plates[i].EntityId, out ProjectPlatePlan? plan))
            {
                if (plan.ThumbnailPath.Length > 0)
                {
                    pictures[i] = plan.ThumbnailPath;
                }

                // 盘次序变过时按源包里的序号取；新加的盘源包里没有。
                if (plan.SourceIndex >= 0)
                {
                    images?.Add(i, plan.SourceIndex + 1);
                }
            }
        }

        var files = new ProjectFileParts(settings, new Dictionary<int, (byte[], byte[])>(), pictures, images);
        ColourSourceParts? colour = colourTransfer ? new ColourSourceParts(colourSource) : null;
        var table = new PartPolicyTable().Add(new FilamentSequenceParts(SamePlates(state, facts)));
        table.Add(files).Add(new ProjectArtefactParts(keepEmbeddedPresets: true, keepPlateImages: keepPlateImages)).Add(new GeometryParts()).Add(new ModelSettingsParts(files))
            .Add(new EmbossFileParts()).Add(new DecalParts()).Add(new AssemblyModelParts()).Add(new ExplosionPlanParts()).Add(new EmbeddedProcessParts(settings, sourcePresetsKept: true));
        // 逐层自定义 G-code 由会话的盘记录写；暂停 / 模板文本取所写的工程配置（未改动时照拷源包的那份）。
        byte[]? written = settings;
        if (written is null && facts.HasProjectSettings)
        {
            try
            {
                written = ProjectSave.ReadProjectSettings(facts.ArchivePath);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                refusal = new("IoError", "Native 3MF writer failed");
                return null;
            }
        }

        table.Add(new CustomGcodeParts(CustomGcodeParts.SettingsText(written)));
        if (colour is not null)
        {
            table.Add(colour);
        }

        return new ProjectWritePlan(state, facts, table, colour);
    }

    /// <summary>
    /// 原版侧栏同步（2.4.1 Plater.cpp 7397–7427，Lix 3bd21e04 Plater.cpp 9590–9619）在自动生成开时把 <c>serialize_custom_entries</c> 的全部行写进工程配置、随工程保存。
    /// 预设可重建时把它叠进全局编辑层 <paramref name="layer"/>（与混色编辑同路，<see cref="MixedFilamentEdit.ProjectApply"/>）；不可重建时换进文件全局配置。
    /// 文件里已是这些行（如本库存过的工程）时不动，照源包逐字节拷贝。开关关时原样返回。
    /// </summary>
    private static ProjectFacts WithAutoRows(DocumentState state, ProjectFacts facts, ref ImmutableSortedDictionary<string, string> layer)
    {
        if (!facts.AutoGenerateGradients)
        {
            return facts;
        }

        const string Key = "mixed_filament_definitions";
        if (facts.ConfigurationSupported)
        {
            if (ProjectLoad.WithLayer(state.Config, layer, out _) is not { } layered)
            {
                return facts;   // 叠不上的编辑层由写出处照旧回 ConfigurationInvalid
            }

            SessionConfig persisted = MixedFilamentEdit.WithAutoRows(layered, ProjectLoad.WithAutoGenerate(layered, facts));
            if (!persisted.TryGet(Key, out string text) || (layered.TryGet(Key, out string current) && current == text))
            {
                return facts;
            }

            layer = layer.SetItem(Key, text);
            return facts with { GlobalOverrides = layer };
        }

        SessionConfig global = SessionConfig.Defaults.Overlay(facts.GlobalConfig);
        SessionConfig saved = MixedFilamentEdit.WithAutoRows(global, ProjectLoad.WithAutoGenerate(global, facts));
        return saved.TryGet(Key, out string defs) && !(facts.GlobalConfig.TryGetValue(Key, out string? before) && before == defs)
            ? facts with { GlobalConfig = facts.GlobalConfig.SetItem(Key, defs) }
            : facts;
    }

    /// <summary>盘集与载入时相同：同样的盘实体 ID、同样的次序（即盘号不变）。没有载入记录时为否。</summary>
    internal static bool SamePlates(DocumentState state, ProjectFacts facts)
    {
        if (facts.LoadedPlateIds is not { } loaded || loaded.Length != state.Plates.Length)
        {
            return false;
        }

        for (int i = 0; i < loaded.Length; i++)
        {
            if (loaded[i] != state.Plates[i].EntityId)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>无编辑层时的 <c>project_settings.config</c>（去掉标定键）：源包原文为底，只把载入后改过的文件键（与 <see cref="ProjectFacts.LoadedGlobalConfig"/>
    /// 不同、新增或删去的）换成会话的值；没有改动、也没有标定键时返回 null（照源包逐字节拷贝）。没有载入记录时全部按 <see cref="ProjectFacts.GlobalConfig"/> 以 <c>save_to_json</c>
    /// 形式写。</summary>
    private static byte[]? FileSettings(ProjectFacts facts, string version)
    {
        if (facts.LoadedGlobalConfig is not { } loaded)
        {
            var saved = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> kv in facts.GlobalConfig)
            {
                if (kv.Key != CalibrationKey && !U1tcoSwitches.IsRetired(kv.Key))
                {
                    saved[kv.Key] = Value(kv.Key, kv.Value);
                }
            }

            return Json(saved, version);
        }

        var root = System.Text.Json.Nodes.JsonNode.Parse(ReadProjectSettings(facts.ArchivePath)) as System.Text.Json.Nodes.JsonObject
            ?? throw new InvalidDataException("project_settings.config is not a JSON object");
        bool changed = root.Remove(CalibrationKey);
        foreach (KeyValuePair<string, string> kv in facts.GlobalConfig)
        {
            if (kv.Key == CalibrationKey || U1tcoSwitches.IsRetired(kv.Key) || (loaded.TryGetValue(kv.Key, out string? before) && before == kv.Value))
            {
                continue;
            }

            root[kv.Key] = Node(kv.Key, kv.Value);
            changed = true;
        }

        // 打开时"自动生成混色渐变"关着：导入已照原版侧栏同步丢掉定义串里的自动行（DocumentImport.WithoutAutoMixRows），原版随即把只含自定义行的序列化写进工程配置、随工程保存
        // 〔2.4.1 Plater.cpp 7397–7427〕；源包里的自动行不照拷（D-MIX-008 §4）。
        const string Definitions = "mixed_filament_definitions";
        if (!facts.AutoGenerateGradients && root[Definitions] is { } raw && DocumentImport.HasAutoRow(RawText(raw)) && facts.GlobalConfig.TryGetValue(Definitions, out string? kept))
        {
            root[Definitions] = Node(Definitions, kept);
            changed = true;
        }

        foreach (KeyValuePair<string, string> kv in loaded)
        {
            if (!facts.GlobalConfig.ContainsKey(kv.Key))
            {
                changed |= root.Remove(kv.Key);
            }
        }

        if (changed)
        {
            foreach (string retired in U1tcoSwitches.RetiredKeys)
            {
                root.Remove(retired);   // 退役开关（D-TCO-038 第 8 节；负责人 12-18 删的三个）：要重写时不写回；原样拷贝（changed = false）时照旧保留
            }
        }

        return changed ? Encoding.UTF8.GetBytes(root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })) : null;
    }

    private static System.Text.Json.Nodes.JsonNode Node(string key, string text)
    {
        ConfigValue v = Value(key, text);
        return v.Shape == ValueShape.Vector
            ? new System.Text.Json.Nodes.JsonArray([.. v.Elements.Select(x => (System.Text.Json.Nodes.JsonNode?)System.Text.Json.Nodes.JsonValue.Create(x))])
            : System.Text.Json.Nodes.JsonValue.Create(v.Text);
    }

    /// <summary>文件里一个键的原文：字符串照原样，数组取第一项（定义串是单项向量）。</summary>
    private static string RawText(System.Text.Json.Nodes.JsonNode node) =>
        node is System.Text.Json.Nodes.JsonArray a ? (a.Count > 0 && a[0] is System.Text.Json.Nodes.JsonValue first && first.TryGetValue(out string? item) ? item : string.Empty)
        : node is System.Text.Json.Nodes.JsonValue v && v.TryGetValue(out string? text) ? text : string.Empty;

    private static ConfigValue Value(string key, string text) =>
        LixDefaults.TryGet(key, out LixDefaults.Entry? e) && e.Type.EndsWith('s') && NativeOptionCodec.TryGetItems(key, text, out string[] items)
            ? ConfigValue.Vector(items)
            : ConfigValue.Scalar(text);

    /// <summary>
    /// 重开比较：以工程载入读回 <paramref name="path"/>，盘数、模型（<see cref="CompareModel"/>）、各盘成员（对象、实例下标）、预设可重建时各盘的有效配置，
    /// 不可重建时文件的全局配置，都须与会话相同。相同返回 null，否则返回原版的差异文字。
    /// </summary>
    internal static string? VerifyProject(string path, DocumentState state, ProjectFacts facts, PresetLibrary library, CancellationToken cancel)
    {
        ProjectLoadOutcome reopened;
        try
        {
            // 重开用本工程的用户预设快照，不读用户目录（结果确定，快照里的预设名字不变）。
            ProjectUserFilaments? users = state.Presets?.Sources is { UserOverlay.Count: > 0 } src ? ProjectUserFilaments.FromSnapshot(src.UserOverlay) : null;
            reopened = ProjectLoad.Run(path, facts.ProcessFollowsNozzle, facts.NozzleFilamentEnabled, library, cancel, displayName: facts.DisplayName.Length > 0 ? facts.DisplayName : null,
                autoGenerateGradients: facts.AutoGenerateGradients, userFilaments: users);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return "Saved project does not reopen: " + e.Message;
        }

        if (!reopened.Succeeded || reopened.State is not { } r || reopened.Facts is not { } rf)
        {
            return "Saved project does not reopen: " + reopened.Message;
        }

        if (r.Plates.Length != state.Plates.Length)
        {
            return "Saved project would reopen with another plate count";
        }

        if (CompareModel(state, r) is { } model)
        {
            return "Saved project would reopen with another model: " + model;
        }

        for (int i = 0; i < state.Plates.Length; i++)
        {
            string plate = (i + 1).ToString(CultureInfo.InvariantCulture);
            if (!MemberIndices(state, state.Plates[i]).SetEquals(MemberIndices(r, r.Plates[i])))
            {
                return "Saved project would reopen plate " + plate + " with other objects";
            }

            if (!facts.ConfigurationSupported)
            {
                continue;
            }

            if (!rf.ConfigurationSupported)
            {
                return "Saved project does not reopen with its presets: " + rf.ConfigurationError;
            }

            SessionConfig? before = ProjectLoad.PlateConfiguration(state, facts, state.Plates[i].EntityId, out _, out string? beforeError);
            SessionConfig? after = ProjectLoad.PlateConfiguration(r, rf, r.Plates[i].EntityId, out _, out string? afterError);
            string? why = before is null || after is null
                ? (before is null && after is null ? null : "composition: " + (beforeError ?? "<composed>") + " != " + (afterError ?? "<composed>"))
                : ConfigDifference(Map(before), Map(after));
            if (why is not null)
            {
                return "Saved project would reopen plate " + plate + " with another configuration: " + why;
            }
        }

        if (!facts.ConfigurationSupported && Difference(Dict(facts.GlobalConfig), Dict(rf.GlobalConfig), IgnoredKeys) is { } global)
        {
            return "Saved project would reopen with another configuration: " + global;
        }

        return null;
    }

    /// <summary>盘成员的（对象下标、实例下标）集合（重开后 ID 换新，按下标比较，同原版）。</summary>
    private static HashSet<(int, int)> MemberIndices(DocumentState state, DocumentPlate plate)
    {
        var index = new Dictionary<(ulong, ulong), (int, int)>();
        for (int o = 0; o < state.Objects.Length; o++)
        {
            for (int k = 0; k < state.Objects[o].Instances.Length; k++)
            {
                index[(state.Objects[o].Id, state.Objects[o].Instances[k].Id)] = (o, k);
            }
        }

        var set = new HashSet<(int, int)>();
        foreach ((ulong, ulong) m in plate.Members ?? [])
        {
            set.Add(index.TryGetValue(m, out (int, int) at) ? at : (-1, -1));
        }

        return set;
    }

    /// <summary>照原版
    /// model_save_config_difference：不比记账键、<c>inherits_group</c>、<c>filament_settings_id</c>；一边一项、另一边全同的向量视为相同；再逐槽比耗材名（重开为在编副本时
    /// <c>inherits_group</c> 的父名也算相同）。</summary>
    private static string? ConfigDifference(Dictionary<string, string> session, Dictionary<string, string> reopened)
    {
        var ignored = new HashSet<string>(ReopenIgnored, StringComparer.Ordinal);
        foreach ((string key, string a) in session)
        {
            if (!reopened.TryGetValue(key, out string? b) || !NativeOptionCodec.TryGetItems(key, a, out string[] x) || !NativeOptionCodec.TryGetItems(key, b, out string[] y)
                || x.Length == y.Length || Math.Min(x.Length, y.Length) != 1)
            {
                continue;
            }

            string single = x.Length == 1 ? x[0] : y[0];
            if (Array.TrueForAll(x.Length == 1 ? y : x, v => v == single))
            {
                ignored.Add(key);
            }
        }

        if (Difference(session, reopened, ignored) is { } why)
        {
            return why;
        }

        string[]? names = Items(session, "filament_settings_id");
        string[]? again = Items(reopened, "filament_settings_id");
        if (names is null && again is null)
        {
            // 只有几何的工程：两边都没有耗材名（原版的配置总带这个键，本库缺省配置不带）。
            return null;
        }

        if (names is null || again is null || names.Length != again.Length)
        {
            return "filament_settings_id: " + (session.GetValueOrDefault("filament_settings_id") ?? "<absent>") + " != "
                + (reopened.GetValueOrDefault("filament_settings_id") ?? "<absent>");
        }

        string[] parents = Items(reopened, "inherits_group") ?? [];
        for (int i = 0; i < names.Length; i++)
        {
            if (names[i] != again[i] && !(i + 1 < parents.Length && parents[i + 1] == names[i]))
            {
                return "filament_settings_id[" + (i + 1).ToString(CultureInfo.InvariantCulture) + "]: " + names[i] + " != " + again[i];
            }
        }

        return null;
    }

    /// <summary>照原版 effective_configs_match：两边键的并集逐个比（不比 <paramref name="ignored"/>）；空的预设元数据可只在一边。</summary>
    private static string? Difference(Dictionary<string, string> a, Dictionary<string, string> b, IEnumerable<string> ignored)
    {
        var skip = new HashSet<string>(ignored, StringComparer.Ordinal);
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in a)
        {
            keys.Add(kv.Key);
        }

        foreach (KeyValuePair<string, string> kv in b)
        {
            keys.Add(kv.Key);
        }
        foreach (string key in keys)
        {
            if (skip.Contains(key))
            {
                continue;
            }

            bool hasLeft = a.TryGetValue(key, out string? left);
            bool hasRight = b.TryGetValue(key, out string? right);
            if (hasLeft && hasRight && left == right)
            {
                continue;
            }

            if ((!hasLeft || !hasRight) && Array.IndexOf(OptionalPresetMetadata, key) >= 0 && (left ?? right)!.Length == 0)
            {
                continue;
            }

            return key + ": " + (hasLeft ? left : "<absent>") + " != " + (hasRight ? right : "<absent>");
        }

        return null;
    }

    private static Dictionary<string, string> Dict(ImmutableSortedDictionary<string, string> map) => new(map, StringComparer.Ordinal);
}
