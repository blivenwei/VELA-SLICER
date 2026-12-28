using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core;
using SlicerNet.Core.Config;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Mdl.ThreeMf.Write;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker;

/// <summary>
/// 热床与耗材的即时检查（D-BED-001 §5）：照会话切片的同一份输入（会话自写的 3MF 加会话配置，工程按盘派生的暂存 3MF 加派生配置，同
/// <see cref="SessionEngineChecks"/> 与 <c>project-slice</c>）执行到 P1，在 P1 产出上用 P2 的同一函数求拦切与提示（<see cref="SliceRunner.BedTypeCheck"/>），不切片。
/// 官方 2.4.1 在改设置、换盘、载入工程时就判（Plater.cpp 22905–22970 <c>sync_cold_plate_notification</c>、13388–13430 <c>notify_filament_compatibility_after_apply</c>），
/// 拦切时切片按钮灰掉（MainFrame.cpp 2040，"全部切片"跳过被拦的盘：Plater.cpp 22527–22550）。
/// 只在盘的生效板型是会出结果的三种时才准备输入：提示只判当前盘，拦切逐盘判（只低温冷打钢板）。任何失败都只是不出结果，切片时 P2 照样判。
/// </summary>
internal static class SessionBedTypeCheck
{
    /// <summary>会出拦切或提示的板型（<c>curr_bed_type</c> 存的值）：低温冷打钢板、光面 PEI、特效纹理。</summary>
    internal static readonly string[] CheckedBedTypes = [CoolSteelBedType, "High Temp Plate", "Graphic Effect Plate"];

    /// <summary>低温冷打钢板（同引擎 <c>GcodeSupportRules.CoolSteelBedType</c>）。</summary>
    internal const string CoolSteelBedType = "Supertack Plate";

    /// <summary>一次检查的结果：当前盘的拦切与提示，及被拦切的盘（模型模式为 0 起盘序号，工程为盘实体号）。</summary>
    internal sealed record Outcome(BedTypeCheckResult? Active, IReadOnlyList<ulong> Blocked);

    /// <summary>模型模式：<paramref name="activePlate"/> 为 0 起盘序号（没有盘记录时为 0）。暂存同 <see cref="SessionEngineChecks"/>（贴花先刷新）。
    /// <paramref name="skipActive"/>：当前盘不在此判（切片前检查已在它自己的准备上判过，<see cref="SessionSliceCheck"/>），只判其余盘的拦切。</summary>
    public static Outcome Model(DocumentState state, int activePlate, bool skipActive = false)
    {
        ArgumentNullException.ThrowIfNull(state);
        int count = Math.Max(1, state.Plates.Length);
        string global = BedOf(state.Config, null);
        var wanted = new List<int>();
        for (int p = 0; p < count; p++)
        {
            string bed = p < state.Plates.Length ? BedOf(state.Config, state.Plates[p].Config) : global;
            if (!(skipActive && p == activePlate) && Wanted(bed, p == activePlate))
            {
                wanted.Add(p);
            }
        }

        if (wanted.Count == 0 || state.IsEmpty)
        {
            return new(null, []);
        }

        BedTypeCheckResult? active = null;
        var blocked = new List<ulong>();
        WithStagedModel(DecalDerivation.Refresh(state), null, bytes =>
        {
            foreach (int p in wanted)
            {
                if (Check(bytes, "model.3mf", state.MixConfig.ToJson(), p + 1) is not { } r)
                {
                    continue;
                }

                if (p == activePlate)
                {
                    active = r;
                }

                if (r.Refusal is not null)
                {
                    blocked.Add((ulong)p);
                }
            }
        });
        return new(active, blocked);
    }

    /// <summary>工程：当前盘 <paramref name="activePlate"/> 与其余盘（盘实体号），每盘按 <c>project-slice</c> 的写法派生、暂存。<paramref name="skipActive"/> 同 <see cref="Model"/>。</summary>
    public static Outcome Project(DocumentState current, ProjectFacts facts, ulong activePlate, bool skipActive = false)
    {
        ArgumentNullException.ThrowIfNull(current);
        BedTypeCheckResult? active = null;
        var blocked = new List<ulong>();
        foreach (DocumentPlate plate in current.Plates)
        {
            bool isActive = plate.EntityId == activePlate;
            if ((skipActive && isActive) || !Wanted(BedOf(current.Config, plate.Config), isActive))
            {
                continue;
            }

            if (ProjectLoad.Derive(current, facts, plate.EntityId, out _, out _, out ProjectPlatePlan? plan) is not { } derived || derived.IsEmpty)
            {
                continue;
            }

            DocumentState view = ProjectLoad.ValidationView(derived, plan!) with { Plates = [plate] };
            BedTypeCheckResult? r = null;
            WithStagedModel(view, Commands.ProjectSliceCommand.StagedPlatePolicy, bytes => r = Check(bytes, "plate.3mf", derived.Config.ToJson(), 1));
            if (r is null)
            {
                continue;
            }

            if (isActive)
            {
                active = r;
            }

            if (r.Refusal is not null)
            {
                blocked.Add(plate.EntityId);
            }
        }

        return new(active, blocked);
    }

    /// <summary>盘的生效板型：盘自己设的，否则工程（会话）的；去掉原版序列化的引号。</summary>
    internal static string BedOf(SessionConfig config, System.Collections.Immutable.ImmutableSortedDictionary<string, string>? plate)
    {
        string? text = plate is not null && plate.TryGetValue("curr_bed_type", out string? own) ? own
            : config.TryGet("curr_bed_type", out string global) ? global : null;
        return text is null ? string.Empty : text.Trim().Trim('"');
    }

    private static bool Wanted(string bed, bool active) =>
        string.Equals(bed, CoolSteelBedType, StringComparison.Ordinal) || (active && Array.IndexOf(CheckedBedTypes, bed) >= 0);

    internal static void WithStagedModel(DocumentState state, IPartPolicy? extra, Action<byte[]> use)
    {
        DirectoryInfo? dir = null;
        try
        {
            dir = Directory.CreateTempSubdirectory("slicecore-bedcheck-");
            string model = Path.Combine(dir.FullName, "model.3mf");
            PartPolicyTable policy = extra is null ? PartPolicyTable.Geometry() : PartPolicyTable.Geometry().Add(extra);
            ThreeMfPackageWriter.Write(state, DocumentSessionHost.StagingGenerator, model, policy, null, replaceExisting: false, stageAsThreeMf: false, System.IO.Compression.CompressionLevel.Fastest,
                System.Threading.CancellationToken.None, PackageUse.EngineOnly);
            if (extra is null)
            {
                WorkerSliceJob.DropProjectSettings(model);   // 模型模式照切片的输入只作几何（同 SessionSliceCheck.Staged）
            }

            use(File.ReadAllBytes(model));
        }
#pragma warning disable CA1031 // 即时检查只是提示与按钮状态：任何失败都不出结果，切片时 P2 照样判。
        catch (Exception)
#pragma warning restore CA1031
        {
        }
        finally
        {
            try
            {
                dir?.Delete(recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>准备到 P1（同 <see cref="SessionEngineChecks"/>）后判；准备不成（空盘、配置被拒等）为 null。</summary>
    private static BedTypeCheckResult? Check(byte[] bytes, string name, byte[] configuration, int plate)
    {
        string full = EngineInfo.Version;
        int plus = full.IndexOf('+', StringComparison.Ordinal);
        var task = new GcodeTaskInputs(DateTime.UnixEpoch, EngineInfo.Name, plus < 0 ? full : full[..plus], plus < 0 ? string.Empty : full[(plus + 1)..], RunMode.Cli);
#pragma warning disable RS0030 // 线程数只影响调度，不进入任何输出（同 PipelineBackend）。
        int threads = Environment.ProcessorCount;
#pragma warning restore RS0030
        var options = new RunOptions(threads, ScheduleMode.Identity, CancellationToken.None);
        M4InputsResult prepared = M4Inputs.Prepare(bytes, name, M4ConfigBase.ConfigFile, configuration, [], plate, task, options, ConfirmedDimensions.Production, sessionOwnedInput: true, appSlice: true);
        if (!prepared.IsOk)
        {
            return null;
        }

        var request = new SliceRequest(prepared.Scene!, prepared.Config!, prepared.Scene!.Objects, prepared.Warnings, threads, ScheduleMode.Identity, wantEstimate: false, wantPreview: false);
        return SliceRunner.BedTypeCheck(request);
    }

    /// <summary>应答 data：<c>{refusal, notes, blockedPlates}</c>（工程为 <c>blockedPlateIds</c>）。消息项为 <c>{messageId, message, params, level}</c>，
    /// <c>level</c> 同切片应答 <c>warnings[]</c> 的级别（1 = 严重警告，<c>W-BED-004</c>）。</summary>
    public static void Write(Utf8JsonWriter w, Outcome outcome, bool project)
    {
        ArgumentNullException.ThrowIfNull(w);
        ArgumentNullException.ThrowIfNull(outcome);
        w.WriteStartObject();
        w.WritePropertyName("refusal");
        if (outcome.Active?.Refusal is { } refusal)
        {
            WriteItem(w, refusal, 0);
        }
        else
        {
            w.WriteNullValue();
        }

        w.WriteStartArray("notes");
        foreach (MessageText note in outcome.Active?.Notes ?? [])
        {
            WriteItem(w, note, WorkerSliceJob.OriginalWarningLevel(note.Code));
        }

        w.WriteEndArray();
        w.WriteStartArray(project ? "blockedPlateIds" : "blockedPlates");
        foreach (ulong p in outcome.Blocked)
        {
            w.WriteNumberValue(p);
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    internal static void WriteItem(Utf8JsonWriter w, MessageText text, int level)
    {
        w.WriteStartObject();
        w.WriteString("messageId", text.Code);
        w.WriteString("message", text.Text);
        w.WriteStartObject("params");
        foreach (MessageArg a in text.Params)
        {
            w.WriteString(a.Name, a.Value);
        }

        w.WriteEndObject();
        w.WriteNumber("level", level);
        w.WriteEndObject();
    }
}
