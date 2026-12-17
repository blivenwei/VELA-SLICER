using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using SlicerNet.Core.Config;
using SlicerNet.Core.Mdl;

namespace SlicerNet.Core.Session;

/// <summary>
/// 工程模式的混色（<c>project-mixed-filament-describe</c> / <c>-preview</c> / <c>-edit</c>）〔RC2 mixed_filament.inc〕。配方读法、预演与编辑共用模型模式的
/// <see cref="Edit"/> / <see cref="State"/>，
/// 配置为工程的全局有效配置（组合 + 全局编辑层，不含盘配置）。原生包装 <c>with_project</c> 把 std::invalid_argument 回 InvalidArgument（模型模式回 InvalidConfiguration），
/// 所以这里的配方失败回 InvalidArgument。
/// </summary>
public static partial class MixedFilamentEdit
{
    /// <summary>工程的全局有效配置：组合结果叠上全局编辑层，不含盘配置。编辑层叠不上时返回 null。工程按打开时开了"自动生成混色渐变"时另叠 <c>u1tco_auto_generate_gradients</c> = 1（只供读配方，写回只写定义串）。
    /// </summary>
    private static SessionConfig? ProjectGlobal(DocumentState state, ProjectFacts facts, out string? problem) =>
        ProjectLoad.WithLayer(state.Config, facts.GlobalOverrides, out problem) is { } c ? ProjectLoad.WithAutoGenerate(c, facts) : null;

    /// <summary>
    /// describe / preview〔orca_project_mixed_filament_query_json〕：<paramref name="edit"/> 为 null 时读当前状态，否则在副本上预演一次编辑
    /// （自动配方回 Unsupported）。不改会话。成功时第二项为状态 JSON（与模型模式同形）。
    /// </summary>
    public static (SessionOutcome Outcome, byte[]? State) ProjectQuery(DocumentState state, ProjectFacts facts, JsonElement? edit)
    {
        System.ArgumentNullException.ThrowIfNull(state);
        System.ArgumentNullException.ThrowIfNull(facts);
        try
        {
            if (ProjectGlobal(state, facts, out string? layerProblem) is not { } c)
            {
                return (SessionOutcome.Fail("ConfigurationInvalid", layerProblem ?? string.Empty), null);
            }

            ImmutableArray<DocumentObject> objects = state.Objects;
            if (edit is { } e)
            {
                if (LegacyAuto(c))
                {
                    return (SessionOutcome.Fail("Unsupported", "Persisted automatic mixed recipes cannot be edited by this engine; original definitions retained"), null);
                }

                (c, objects) = Edit(c, objects, e, state, new SortedSet<int>());
            }

            return (new SessionOutcome(SessionOutcome.Success, null), State(c, objects));
        }
        catch (MixedFilamentException ex)
        {
            return (SessionOutcome.Fail("InvalidArgument", ex.Message), null);
        }
    }

    /// <summary>edit：次序与文字照原生：成员表或预设不可重建 → 自动配方 → 编辑字段 → synchronize 或 upsert / remap / delete → 新定义写进全局编辑层与各盘组合 → 逐盘校验。
    /// <paramref name="library"/> 只在 synchronize 时用。</summary>
    public static DocumentState? ProjectApply(DocumentState state, ProjectFacts current, JsonElement edit, PresetLibrary? library, string? flushDataDir,
        out ProjectFacts? facts, out string code, out string? message)
    {
        System.ArgumentNullException.ThrowIfNull(state);
        System.ArgumentNullException.ThrowIfNull(current);
        facts = null;
        if (!current.MembershipVerified || !current.ConfigurationSupported)
        {
            return ProjectEditSupport.Fail<DocumentState>("Unsupported", "Project membership/configuration reconstruction unsupported", out code, out message);
        }

        // 盘锁不挡（同模型模式 Apply，对齐原版 is_locked 只挡摆放 / 朝向）。

        if (ProjectGlobal(state, current, out string? layerProblem) is not { } global)
        {
            return ProjectEditSupport.Fail<DocumentState>("ConfigurationInvalid", layerProblem, out code, out message);
        }

        DocumentState candidate = state;
        ProjectFacts nextFacts = current;
        SessionConfig config;
        ImmutableArray<DocumentObject> objects;
        try
        {
            if (LegacyAuto(global))
            {
                return ProjectEditSupport.Fail<DocumentState>("Unsupported", "Persisted automatic mixed recipes cannot be edited by this engine; original definitions retained",
                    out code, out message);
            }

            EditFieldsCheck(edit);
            if (edit.TryGetProperty("operation", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "synchronize")
            {
                // bridge_mixed_sync_project〔mixed_filament_sync.inc〕。
                JsonElement sync = Get(edit, "synchronization");
                if (state.Presets?.Sources?.Request.Filaments.Count != 4)
                {
                    throw new MixedFilamentException("Device mixing requires four fixed physical source slots");
                }

                (List<string> presets, List<string> colors, string definitions) = SyncFields(sync);
                if (library is null)
                {
                    return ProjectEditSupport.Fail<DocumentState>("ConfigurationInvalid", "Preset resources are not available: the worker was started without --resources.",
                        out code, out message);
                }

                ProjectEditOutcome synced = ProjectConfigEdit.MixedSync(state, current, library, presets, colors, definitions, flushDataDir);
                if (!synced.Succeeded)
                {
                    return ProjectEditSupport.Fail<DocumentState>(synced.Code, synced.Message, out code, out message);
                }

                candidate = synced.State!;
                nextFacts = synced.Facts!;
                if (ProjectGlobal(candidate, nextFacts, out string? syncedProblem) is not { } syncedGlobal)
                {
                    return ProjectEditSupport.Fail<DocumentState>("ConfigurationInvalid", syncedProblem, out code, out message);
                }

                // bridge_mixed_sync_remap：逐层换色 / 换耗材的目标与颜色先于其余检查改写〔sync.inc〕。
                candidate = candidate with { Plates = RemapPlateGcodes(candidate.Plates, sync, syncedGlobal) };
                (config, objects) = SyncRemap(syncedGlobal, candidate.Objects, sync, candidate);
            }
            else
            {
                (config, objects) = Edit(global, state.Objects, edit, state, new SortedSet<int>());
            }
        }
        catch (MixedFilamentException ex)
        {
            return ProjectEditSupport.Fail<DocumentState>("InvalidArgument", ex.Message, out code, out message);
        }

        // 新定义写进全局编辑层与工程组合〔mixed_filament.inc：global_overrides 与 bundle->project_config〕；有效配置 = 组合 + 编辑层 + 盘配置。
        string definitionsText = NativeOptionCodec.BuildVector("mixed_filament_definitions", [Definitions(config)]);
        SessionConfig composedGlobal = candidate.Config;
        SessionConfig nextGlobal = composedGlobal.With("mixed_filament_definitions", definitionsText);
        ImmutableDictionary<ulong, ProjectPlatePlan>.Builder plans = nextFacts.Plates.ToBuilder();
        foreach (KeyValuePair<ulong, ProjectPlatePlan> kv in nextFacts.Plates)
        {
            if (kv.Value.Composed is { } composed)
            {
                plans[kv.Key] = kv.Value with
                {
                    Composed = ReferenceEquals(composed, composedGlobal) ? nextGlobal : composed.With("mixed_filament_definitions", definitionsText),
                };
            }
        }

        candidate = candidate with { Config = nextGlobal, Objects = objects };
        nextFacts = nextFacts with
        {
            Plates = plans.ToImmutable(),
            GlobalOverrides = nextFacts.GlobalOverrides.SetItem("mixed_filament_definitions", definitionsText),
        };
        if (!ProjectEditSupport.ValidatePlates(candidate, nextFacts, out code, out message))
        {
            return null;
        }

        facts = nextFacts;
        return candidate;
    }

    /// <summary>同步字段：恰为 presets、colors、definitions、assignments 四项；各项按 nlohmann 取值（类型不合回其文字）。项数与长度由 <see cref="ProjectConfigEdit.MixedSync"/>
    /// 查。</summary>
    private static (List<string> Presets, List<string> Colors, string Definitions) SyncFields(JsonElement sync)
    {
        if (sync.ValueKind != JsonValueKind.Object || sync.EnumerateObject().Count() != 4 || !sync.TryGetProperty("presets", out JsonElement pr)
            || !sync.TryGetProperty("colors", out JsonElement co) || !sync.TryGetProperty("definitions", out JsonElement de) || !sync.TryGetProperty("assignments", out _))
        {
            throw new MixedFilamentException("Invalid device recipe synchronization fields");
        }

        return (Strings(pr), Strings(co), Text(de));
    }

    /// <summary>各盘逐层自定义 G-code 的换料、换色命令按同步的 <c>assignments</c> 改目标：有这类命令且某个目标是混色（&gt; 4）时照原版文字拒绝；目标在表中的改为表中的号，颜色取新配置的 <c>filament_colour</c>
    /// 第 extruder 项。</summary>
    internal static ImmutableArray<DocumentPlate> RemapPlateGcodes(ImmutableArray<DocumentPlate> plates, JsonElement sync, SessionConfig config)
    {
        if (!sync.TryGetProperty("assignments", out JsonElement assignments) || assignments.ValueKind != JsonValueKind.Object)
        {
            return plates;
        }

        bool virtualTarget = false;
        foreach (JsonProperty a in assignments.EnumerateObject())
        {
            if (a.Value.ValueKind == JsonValueKind.Number && a.Value.TryGetDouble(out double target) && target > 4)
            {
                virtualTarget = true;
            }
        }

        string[] colors = config.TryGet("filament_colour", out string canonical) && NativeOptionCodec.TryGetItems("filament_colour", canonical, out string[] items) ? items : [];
        ImmutableArray<DocumentPlate>.Builder result = plates.ToBuilder();
        for (int i = 0; i < plates.Length; i++)
        {
            if (plates[i].CustomGcodes is not { } info)
            {
                continue;
            }

            var codes = new List<CustomGcodeItem>(info.Items.Count);
            bool changed = false;
            foreach (CustomGcodeItem item in info.Items)
            {
                if (item.Type is not (CustomGcodeItem.ToolChange or CustomGcodeItem.ColorChange))
                {
                    codes.Add(item);
                    continue;
                }

                if (virtualTarget)
                {
                    throw new MixedFilamentException("Per-layer tool changes cannot be mapped to mixed recipes yet; use physical nozzle targets");
                }

                int extruder = item.Extruder;
                if (assignments.TryGetProperty(extruder.ToString(CultureInfo.InvariantCulture), out JsonElement mapped) && mapped.ValueKind == JsonValueKind.Number)
                {
                    extruder = mapped.TryGetInt32(out int m) ? m : (int)mapped.GetDouble();
                }

                string color = extruder > 0 && extruder <= colors.Length ? colors[extruder - 1] : item.Color;
                CustomGcodeItem next = item with { Extruder = extruder, Color = color };
                changed |= next != item;
                codes.Add(next);
            }

            if (changed)
            {
                result[i] = plates[i] with { CustomGcodes = info with { Items = codes } };
            }
        }

        return result.ToImmutable(); // 空数组的 ToBuilder 容量为 8，MoveToImmutable 会抛（无盘模型的同步曾令 Worker 退出）
    }
}
